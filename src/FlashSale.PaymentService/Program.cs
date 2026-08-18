using FlashSale.Application.Interfaces;
using FlashSale.Application.Telemetry;
using FlashSale.Infrastructure.ExternalServices;
using FlashSale.Infrastructure.HealthChecks;
using FlashSale.Infrastructure.Telemetry;
using FlashSale.PaymentService.Endpoints;
using FlashSale.PaymentService.Middleware;
using Microsoft.OpenApi.Models;
using Serilog;

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    Log.Information("Starting FlashSale.PaymentService");

    var builder = WebApplication.CreateBuilder(args);

    // WithFlashSaleTraceContext (task 9.5): TraceId/SpanId trên mọi log line — đây là service
    // Api gọi qua HTTP, nên một payment lỗi phải tra được từ trace của request gốc.
    builder.Host.UseSerilog((ctx, services, cfg) =>
        cfg.ReadFrom.Configuration(ctx.Configuration)
            .ReadFrom.Services(services)
            .Enrich.WithFlashSaleTraceContext());

    // ─── Swagger ──────────────────────────────────────────────
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen(options =>
    {
        options.SwaggerDoc("v1", new OpenApiInfo
        {
            Title = "FlashSale Payment Service",
            Version = "v1",
            Description = "Mock payment gateway for flash sale charge requests"
        });
    });

    // ─── Payment gateway (mock) ────────────────────────────────
    // Singleton: in-memory idempotency cache phải sống cùng process
    builder.Services.AddSingleton<IPaymentGateway, MockPaymentGateway>();

    // ─── Health check (task 9.2) ────────────────────────────────
    // PaymentService KHÔNG chạm Postgres, Redis, hay RabbitMQ — nó chỉ gọi
    // IPaymentGateway (mock gateway in-process). Bare AddHealthChecks() cũ tương đương
    // FlashSaleDependency.None: readiness của service này đúng nghĩa là "process nhận
    // request được", không phải một cái cờ quên gắn dependency. Xem ghi chú "as applicable"
    // trong doc-comment của HealthCheckExtensions.
    builder.Services.AddFlashSaleHealthChecks(builder.Configuration, FlashSaleDependency.None);

    // ─── OpenTelemetry (task 9.1) ───────────────────────────────
    builder.Services.AddFlashSaleTelemetry(
        serviceName: TelemetryExtensions.PaymentActivitySource,
        meterName: TelemetryExtensions.PaymentMeterName,
        configuration: builder.Configuration);

    var app = builder.Build();

    app.UseSerilogRequestLogging();

    // ─── Request metrics (task 12.4) ───────────────────────────────────────────
    app.UseRequestMetrics();

    if (app.Environment.IsDevelopment())
    {
        app.UseSwagger();
        app.UseSwaggerUI(options =>
        {
            options.SwaggerEndpoint("/swagger/v1/swagger.json", "Payment v1");
        });
    }

    app.MapPaymentEndpoints();

    app.MapFlashSaleHealthChecks();

    // ─── Metrics endpoint (task 12.3) ──────────────────────────────
    app.MapPrometheusScrapingEndpoint();

    app.Run();
}
catch (Exception ex)
{
    FlashSaleMetrics.ErrorRate.Add(1,
        new KeyValuePair<string, object?>(FlashSaleMetrics.KindLabel, "startup"));

    Log.Fatal(ex, "FlashSale.PaymentService terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}

public partial class Program;
