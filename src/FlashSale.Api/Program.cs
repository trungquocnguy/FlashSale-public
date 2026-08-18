using System.Text;
using FlashSale.Api.Endpoints;
using FlashSale.Api.Middleware;
using FlashSale.Application.Services;
using FlashSale.Application.Telemetry;
using FlashSale.Application.Validators;
using FlashSale.Infrastructure.Extensions;
using FlashSale.Infrastructure.HealthChecks;
using FlashSale.Infrastructure.Messaging;
using FlashSale.Infrastructure.Telemetry;
using FluentValidation;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Serilog;

// ─── Constants ─────────────────────────────────────────────────────────────────
const int MaxRequestBodyBytes = 1 * 1024 * 1024; // 1 MB (task 11.6)
const string CorsPolicyName = "FlashSaleOrigins";

// ─── Bootstrap logger (chỉ dùng trước khi app build xong) ────────────────────
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    Log.Information("Starting FlashSale.Api");

    var builder = WebApplication.CreateBuilder(args);

    // ─── 0. Kestrel body-size limit (PRD:277, task 11.6) ──────────────────────
    // 1 MB. Mọi request body hợp lệ của Api này chỉ là JSON vài trăm byte
    // (queue/register/waitlist/pay), nên đây là mức thoáng gấp nhiều lần nhu cầu thật
    // mà vẫn chặn được việc dồn một body khổng lồ để chiếm memory và thread của server.
    //
    // Kestrel tự trả 413 Payload Too Large khi vượt — không cần middleware nào.
    // Default của Kestrel là 30 MB, tức là chưa cấu hình thì mỗi request rác được phép
    // gấp 30 lần trần này.
    builder.WebHost.ConfigureKestrel(options =>
        options.Limits.MaxRequestBodySize = MaxRequestBodyBytes);

    // ─── 1. Serilog ───────────────────────────────────────────────────────────
    // WithFlashSaleTraceContext (task 9.5): mỗi log line mang TraceId/SpanId để đi từ log
    // sang Jaeger. Gọi trong code chứ không khai trong "Enrich": [...] của appsettings —
    // xem doc-comment của extension.
    builder.Host.UseSerilog((ctx, services, cfg) =>
        cfg.ReadFrom.Configuration(ctx.Configuration)
           .ReadFrom.Services(services)
           .Enrich.WithFlashSaleTraceContext());

    // ─── 2. Swagger ───────────────────────────────────────────────────────────
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen(options =>
    {
        options.SwaggerDoc("v1", new OpenApiInfo
        {
            Title = "FlashSale API",
            Version = "v1",
            Description = "Flash Sale distributed system — Phase 1a"
        });

        // JWT Bearer scheme → Swagger UI có nút "Authorize"
        options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
        {
            Name = "Authorization",
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
            In = ParameterLocation.Header,
            Description = "Paste JWT token (không cần prefix 'Bearer')"
        });

        options.AddSecurityRequirement(new OpenApiSecurityRequirement
        {
            {
                new OpenApiSecurityScheme
                {
                    Reference = new OpenApiReference
                    {
                        Type = ReferenceType.SecurityScheme,
                        Id = "Bearer"
                    }
                },
                []
            }
        });
    });

    // ─── 3. JWT Authentication ────────────────────────────────────────────────
    string jwtSecret = builder.Configuration["Jwt:Secret"]
        ?? throw new InvalidOperationException("Jwt:Secret is not configured");

    builder.Services
        .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                ValidIssuer = builder.Configuration["Jwt:Issuer"],
                ValidAudience = builder.Configuration["Jwt:Audience"],
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret)),
                ClockSkew = TimeSpan.Zero // Không cho phép lệch giờ — strict validation
            };
        });

    builder.Services.AddAuthorizationBuilder()
        .AddPolicy("AdminPolicy", policy =>
            policy.RequireRole("admin"));

    // ─── 3b. CORS allowlist (PRD:278, task 11.6) ──────────────────────────────
    // Origins nằm trong config, KHÔNG cứng trong code — production origins không được checkin
    // vào git, và từng môi trường (dev/staging/prod) có origins khác nhau.
    //
    // Không cho phép `*` (AllowAnyOrigin) dù ở bất kỳ môi trường nào: spec campaign-lifecycle
    // và PRD:278 nói rõ "explicit origins, never *". Wildcard origin là credential leak
    // waiting to happen — mỗi CORS preflight từ một site độc đáo trả về origin của nó trong
    // Access-Control-Allow-Origin, khiến browser của victim gửi cookie/JWT cho attacker.
    //
    // Cấu hình RỖNG → AddCors không chạy. Đây là quyết định có chủ đích: nếu origins bị quên
    // thì mọi request CORS fail hẳn — loud, tức thì, không ảnh hưởng server-to-server — thay
    // vì chấp nhận `*` một cách âm thầm và mở toang cửa.
    string[] allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
        ?? [];

    if (allowedOrigins.Length > 0)
    {
        builder.Services.AddCors(options =>
        {
            options.AddPolicy(CorsPolicyName, policy =>
            {
                policy.WithOrigins(allowedOrigins)
                      .AllowAnyMethod()
                      .AllowAnyHeader()
                      .AllowCredentials(); // JWT trong Authorization header, hoặc cookie
            });
        });
    }

    // ─── 4. Infrastructure (DB + Redis + Services) ────────────────────────────
    builder.Services.AddInfrastructure(builder.Configuration);

    // ─── 4b. Payment HTTP client ──────────────────────────────────────────────
    builder.Services.AddResilientPaymentHttpClient(builder.Configuration);

    // ─── 5. MassTransit producer (Phase 1b) ────────────────────────
    // API chỉ publish, không consume. Worker có consumer riêng.
    // Skip khi chạy integration tests — fixture sẽ register cả producer + consumer
    // trong cùng process, tránh RemoveMassTransitServices hack.
    if (!builder.Environment.IsEnvironment("Testing"))
    {
        builder.Services.AddMessagingProducer(builder.Configuration);
    }

    // ─── 6. EnqueueService (API use case) ──────────────────────────
    builder.Services.AddScoped<EnqueueService>();

    // ─── 6b. Throttling switches (task 5.7) ────────────────────────
    // Singleton đọc một lần lúc khởi động: hai middleware chống tải nằm trên hot path,
    // không nên parse config mỗi request. Default = bật, TẮT dưới environment "Testing"
    // (ConcurrencyTests bắn 50 request đồng thời từ một host và assert mọi response 200).
    // Cờ đọc từ IConfiguration nên RateLimitTests (task 10.2) bật lại được bằng
    // Throttling:RateLimit:Enabled = true — xem ThrottlingOptions.
    builder.Services.AddSingleton(sp => ThrottlingOptions.FromConfiguration(
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<IHostEnvironment>()));

    // ─── 7. FluentValidation ───────────────────────────────────────
    // Scan assembly Application → register mọi AbstractValidator<T> (QueueRequestValidator).
    // Minimal API không tự chạy validator như MVC: chỉ register là làm cho IValidator<T>
    // resolve được, endpoint vẫn phải gọi ValidateAsync tường minh (xem QueueEndpoints).
    builder.Services.AddValidatorsFromAssemblyContaining<QueueRequestValidator>();

    // ─── 8. Health checks (task 9.2 / 9.2b) ────────────────────────
    // Api chạm cả ba dependency: Postgres (order/campaign), Redis (stock/rate-limit/whitelist),
    // RabbitMQ (publish ProcessOrderMessage). Mất bất kỳ cái nào thì request thật sẽ fail,
    // nên readiness phải phản ánh đúng ba cái đó — không phải "process còn sống" như
    // placeholder /health cũ.
    builder.Services.AddFlashSaleHealthChecks(
        builder.Configuration,
        FlashSaleDependency.Postgres | FlashSaleDependency.Redis | FlashSaleDependency.RabbitMq);

    // ─── 9. OpenTelemetry (task 9.1) ────────────────────────────────
    // Sau AddInfrastructure: AddFlashSaleTelemetry bật Redis instrumentation dựa trên việc
    // IConnectionMultiplexer đã có trong service collection hay chưa (đọc collection ngay lúc
    // gọi — xem doc-comment của TelemetryExtensions).
    builder.Services.AddFlashSaleTelemetry(
        serviceName: TelemetryExtensions.ApiActivitySource,
        meterName: TelemetryExtensions.ApiMeterName,
        configuration: builder.Configuration);

    // Collector cho hai gauge toàn hệ thống (queue_depth, stock_remaining). Đăng ký ở ĐÂY
    // chứ không trong AddInfrastructure: gauge nằm trên ApiMeterName, và chỉ host này
    // AddMeter tên đó. Worker/PaymentService chạy collector sẽ thu đúng dữ liệu nhưng không
    // expose được qua /metrics của chúng.
    builder.Services.AddFlashSaleMetricsCollector();

    // ─── Build ────────────────────────────────────────────────────────────────
    var app = builder.Build();

    app.UseGlobalExceptionHandler();

    app.UseSerilogRequestLogging(options =>
    {
        // Thêm business context vào access log
        options.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
        {
            diagnosticContext.Set("UserId", httpContext.User.FindFirst("sub")?.Value ?? "anonymous");
            diagnosticContext.Set("RequestHost", httpContext.Request.Host.Value);
        };
    });

    // ─── Request metrics (task 12.4) ───────────────────────────────────────────
    // Đo request_duration histogram cho mọi request. Đặt SAU logging, TRƯỚC authentication
    // để đo toàn bộ pipeline.
    app.UseRequestMetrics();

    // ─── Middleware pipeline ───────────────────────────────────────────────────
    if (app.Environment.IsDevelopment())
    {
        app.UseSwagger();
        app.UseSwaggerUI(options =>
        {
            options.SwaggerEndpoint("/swagger/v1/swagger.json", "FlashSale API v1");
            options.DisplayRequestDuration(); // hiện thời gian xử lý mỗi request
        });
    }

    app.UseAuthentication();
    app.UseAuthorization();

    // CORS SAU authentication: CORS preflight (OPTIONS) không mang JWT, nên nếu UseCors đứng
    // sau UseAuthentication thì preflight vẫn xử lý được mà không cần JWT. Nếu đổi thứ tự
    // (CORS trước auth) thì preflight cũng pass, nhưng các middleware khác có thể dính vào
    // preflight khi không nên.
    //
    // Chỉ chạy khi config có origins — xem phần AddCors bên trên.
    string[] configuredOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
        ?? [];
    if (configuredOrigins.Length > 0)
    {
        app.UseCors(CorsPolicyName);
    }

    // Custom middleware — thứ tự theo Implementing.md:2464-2467 / HLD Diagram 2 (task 5.6)
    app.UseRateLimit();             // 1. Chặn bot flood/quá tải sớm nhất, trước khi chạm campaign/idempotency
    app.UseCampaignStatusCheck();   // 2. Reject SOLD_OUT
    app.UseIdempotencyCheck();      // 3. Block duplicate requests
    app.UseQueueDepthGuard();       // 4. Load shedding theo độ sâu queue, ngay trước khi enqueue

    // ─── Endpoints ────────────────────────────────────────────────────────────
    app.MapCampaignEndpoints();
    app.MapRegistrationEndpoints();
    app.MapQueueEndpoints();
    app.MapPaymentEndpoints();      // POST /api/orders/{id}/pay + GET /api/orders/{id} (task 4.4)
    app.MapWaitlistEndpoints();     // POST /api/campaigns/{id}/waitlist (task 6.4)
    app.MapAdminCampaignEndpoints();// PATCH /api/admin/campaigns/{id}/status (task 11.4)

    // ─── Health probes (task 9.2b) ─────────────────────────────────────────────
    // Thay placeholder MapGet("/health", ...) cũ — nó luôn trả healthy mà không check gì,
    // tệ hơn không có probe vì giữ một pod đã chết trong load-balancer rotation.
    app.MapFlashSaleHealthChecks();

    // ─── Metrics endpoint (task 12.3) ──────────────────────────────────────────
    // GET /metrics — Prometheus text format. ANONYMOUS (scraper không có JWT), chỉ expose
    // trên internal network, KHÔNG public. Metrics không chứa PII (task 12.5).
    app.MapPrometheusScrapingEndpoint();

    app.Run();
}
catch (Exception ex)
{
    FlashSaleMetrics.ErrorRate.Add(1,
        new KeyValuePair<string, object?>(FlashSaleMetrics.KindLabel, "startup"));

    Log.Fatal(ex, "FlashSale.Api terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}

// Cần có partial class để WebApplicationFactory trong IntegrationTests nhận ra Program
public partial class Program { }
