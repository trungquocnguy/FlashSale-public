using FlashSale.Application.Telemetry;
using FlashSale.Infrastructure.Extensions;
using FlashSale.Infrastructure.HealthChecks;
using FlashSale.Infrastructure.Messaging;
using FlashSale.Infrastructure.Telemetry;
using Serilog;

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    Log.Information("Starting FlashSale.Worker");

    // WebApplication.CreateBuilder, KHÔNG còn Host.CreateApplicationBuilder (task 9.2).
    // Worker cần một HTTP server để serve /health/live + /health/ready (PRD P0-7) — và
    // /metrics khi task 12.3 tới. Consumer MassTransit không đổi gì: chúng chạy qua
    // IHostedService mà AddMessagingConsumer register, và WebApplication cũng là một IHost.
    var builder = WebApplication.CreateBuilder(args);

    // ─── 1. Serilog ────────────────────────────────────────────────
    // builder.Host.UseSerilog thay cho AddSerilog: cùng kết quả, nhưng đây là dạng
    // Serilog.AspNetCore dùng ở ba service HTTP còn lại — giữ cả bốn giống nhau.
    builder.Host.UseSerilog((ctx, services, cfg) =>
        cfg.ReadFrom.Configuration(ctx.Configuration)
           .ReadFrom.Services(services)
           .Enrich.WithFlashSaleTraceContext());

    // ─── 2. Infrastructure (DB + Redis + Services) ─────────────────
    // Worker cần FULL infrastructure: DB context, Redis, repositories,
    // OrderProcessingService — tất cả tái sử dụng từ Phase 1A.
    builder.Services.AddInfrastructure(builder.Configuration);

    // ─── 3. MassTransit consumer ───────────────────────────────────
    // AddConsumers(assembly) sẽ scan và register tất cả IConsumer<T>
    // trong assembly chứa OrderProcessingConsumer (Infrastructure assembly).
    // Worker project chỉ host — không chứa Consumer logic.
    builder.Services.AddMessagingConsumer<MessagingAssemblyMarker>(builder.Configuration);

    // ─── 3b. Graceful shutdown (PRD P0-6, task 11.1) ────────────────
    // Đặt trần cho bước drain (MassTransitHostOptions) và nới cửa sổ shutdown của host cho
    // rộng hơn trần đó — chỉ gọi ở đây, không gọi ở Api: xem doc-comment của
    // GracefulShutdownExtensions về lý do chỉ host có consumer cần nó.
    builder.Services.AddFlashSaleGracefulShutdown();

    // ─── 4. Health checks (task 9.2) ───────────────────────────────
    // Worker chạm cả ba: DB (INSERT order), Redis (stock/ticket counter), broker (consume).
    // Mất bất kỳ cái nào thì nó không xử lý được message nào → không ready.
    builder.Services.AddFlashSaleHealthChecks(
        builder.Configuration,
        FlashSaleDependency.Postgres | FlashSaleDependency.Redis | FlashSaleDependency.RabbitMq);

    // ─── 5. OpenTelemetry (task 9.1) ───────────────────────────────
    // PHẢI gọi SAU AddInfrastructure: AddFlashSaleTelemetry bật Redis instrumentation dựa
    // trên việc IConnectionMultiplexer đã có trong service collection hay chưa, và nó đọc
    // collection ngay tại thời điểm gọi (xem doc-comment của TelemetryExtensions).
    builder.Services.AddFlashSaleTelemetry(
        serviceName: TelemetryExtensions.WorkerActivitySource,
        meterName: TelemetryExtensions.WorkerMeterName,
        configuration: builder.Configuration);

    var app = builder.Build();

    app.UseSerilogRequestLogging();

    // ─── Health probes ─────────────────────────────────────────────
    app.MapFlashSaleHealthChecks();

    // ─── Metrics endpoint (task 12.3) ──────────────────────────────
    // GET /metrics — Prometheus scraping endpoint, anonymous, internal-only.
    app.MapPrometheusScrapingEndpoint();

    app.Run();
}
catch (Exception ex)
{
    FlashSaleMetrics.ErrorRate.Add(1,
        new KeyValuePair<string, object?>(FlashSaleMetrics.KindLabel, "startup"));

    Log.Fatal(ex, "FlashSale.Worker terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}

// Partial class cho integration testing (tương tự như API).
public partial class Program { }
