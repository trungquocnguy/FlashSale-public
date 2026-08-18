using System.Text;
using FlashSale.Application.Interfaces;
using FlashSale.Application.Telemetry;
using FlashSale.Infrastructure.HealthChecks;
using FlashSale.Infrastructure.Services;
using FlashSale.Infrastructure.Telemetry;
using FlashSale.SseService.Endpoints;
using FlashSale.SseService.Middleware;
using FlashSale.SseService.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Serilog;
using StackExchange.Redis;

Log.Logger = new LoggerConfiguration().WriteTo.Console().CreateBootstrapLogger();

try
{
    Log.Information("Starting FlashSale.SseService");

    var builder = WebApplication.CreateBuilder(args);

    // WithFlashSaleTraceContext (task 9.5): TraceId/SpanId trên mọi log line.
    builder.Host.UseSerilog((ctx, services, cfg) =>
        cfg.ReadFrom.Configuration(ctx.Configuration)
            .ReadFrom.Services(services)
            .Enrich.WithFlashSaleTraceContext());

    // ─── JWT validation (shared Secret với Api) ─────────────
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
                ClockSkew = TimeSpan.Zero
            };

            // SSE dùng EventSource — browser không cho set Authorization header.
            // Workaround: accept token qua query string `?token=...`
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    string? token = context.Request.Query["token"].FirstOrDefault();
                    if (!string.IsNullOrEmpty(token)
                        && context.HttpContext.Request.Path.StartsWithSegments("/sse"))
                    {
                        context.Token = token;
                    }
                    return Task.CompletedTask;
                }
            };
        });

    builder.Services.AddAuthorization();

    // ─── Queue token (task 7.2, design.md Decision 6) ───────
    // queueToken KHÔNG đi qua JwtBearer pipeline phía trên (nó không có sub/nameidentifier) —
    // validate tường minh trong SseEndpoints qua IQueueTokenService.TryValidate.
    builder.Services.AddSingleton<IQueueTokenService, JwtQueueTokenService>();

    // ─── Redis (Pub/Sub source) ─────────────────────────────
    builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
    {
        string connString = builder.Configuration["Redis:ConnectionString"]
            ?? throw new InvalidOperationException("Redis:ConnectionString is not configured");
        return ConnectionMultiplexer.Connect(connString);
    });

    // ─── Connection registry + subscriber ───────────────────
    builder.Services.AddSingleton<ConnectionRegistry>();
    builder.Services.AddHostedService<RedisSubscriberHostedService>();

    // ─── Health check (task 9.2) ─────────────────────────────
    // SseService chỉ đọc Redis Pub/Sub — không có Postgres, không publish lên RabbitMQ.
    builder.Services.AddFlashSaleHealthChecks(builder.Configuration, FlashSaleDependency.Redis);

    // ─── OpenTelemetry ──────────────────────────────────────
    builder.Services.AddFlashSaleTelemetry(
        serviceName: TelemetryExtensions.SseActivitySource,
        meterName: TelemetryExtensions.SseMeterName,
        configuration: builder.Configuration);

    var app = builder.Build();

    app.UseSerilogRequestLogging();

    // ─── Request metrics (task 12.4) ───────────────────────────────────────────
    app.UseRequestMetrics();

    app.UseAuthentication();
    app.UseAuthorization();

    app.MapSseEndpoints();

    app.MapFlashSaleHealthChecks();

    // ─── Metrics endpoint (task 12.3) ──────────────────────────────
    app.MapPrometheusScrapingEndpoint();

    app.Run();
}
catch (Exception ex)
{
    FlashSaleMetrics.ErrorRate.Add(1,
        new KeyValuePair<string, object?>(FlashSaleMetrics.KindLabel, "startup"));

    Log.Fatal(ex, "FlashSale.SseService terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}

public partial class Program { }