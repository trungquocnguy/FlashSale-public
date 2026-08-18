using FlashSale.Application.Telemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using StackExchange.Redis;

namespace FlashSale.Infrastructure.Telemetry;

/// <summary>
/// Shared OpenTelemetry wiring cho cả 4 service (Api, Worker, PaymentService, SseService).
/// Đặt ở Infrastructure vì cả 4 service đều dùng chung một pipeline.
/// </summary>
public static class TelemetryExtensions
{
    /// <summary>ActivitySource name cho FlashSale.Api.</summary>
    public const string ApiActivitySource = "FlashSale.Api";

    /// <summary>
    /// ActivitySource name cho FlashSale.Worker.
    ///
    /// <para>
    /// Trỏ vào <see cref="OrderPipelineTelemetry.ActivitySourceName"/> thay vì gõ lại
    /// "FlashSale.Worker" (task 9.4): đó là tên mà business span thực sự phát ra dưới, và
    /// <c>AddSource</c> bên dưới phải đăng ký ĐÚNG tên đó. Hai chuỗi rời nhau thì lệch một ký tự
    /// sẽ làm OTel bỏ qua toàn bộ span nghiệp vụ — không lỗi build, không lỗi runtime, chỉ là một
    /// trace thiếu span.
    /// </para>
    /// </summary>
    public const string WorkerActivitySource = OrderPipelineTelemetry.ActivitySourceName;

    /// <summary>ActivitySource name cho FlashSale.PaymentService.</summary>
    public const string PaymentActivitySource = "FlashSale.PaymentService";

    /// <summary>ActivitySource name cho FlashSale.SseService.</summary>
    public const string SseActivitySource = "FlashSale.SseService";

    /// <summary>Meter name cho FlashSale.Api (task 12.2).</summary>
    public const string ApiMeterName = "FlashSale.Api";

    /// <summary>Meter name cho FlashSale.Worker (task 12.2).</summary>
    public const string WorkerMeterName = "FlashSale.Worker";

    /// <summary>Meter name cho FlashSale.PaymentService (task 12.2).</summary>
    public const string PaymentMeterName = "FlashSale.PaymentService";

    /// <summary>Meter name cho FlashSale.SseService (task 12.2).</summary>
    public const string SseMeterName = "FlashSale.SseService";

    /// <summary>Endpoint OTLP mặc định khi config không khai báo (Jaeger/Collector gRPC).</summary>
    public const string DefaultOtlpEndpoint = "http://localhost:4317";

    /// <summary>
    /// Register OpenTelemetry tracing + metrics + OTLP exporter (task 12.2). Service name và endpoint
    /// đọc từ config (<c>OpenTelemetry:OtlpEndpoint</c>, default <see cref="DefaultOtlpEndpoint"/>).
    ///
    /// Export bằng OTLP/gRPC — Jaeger nhận OTLP native (exporter Jaeger riêng đã deprecated),
    /// nên "OpenTelemetry → Jaeger" trong tài liệu vẫn đúng về đích đến.
    ///
    /// Metrics pipeline (task 12.2) exports qua Prometheus scrape endpoint (`/metrics`) thay vì OTLP
    /// push — Prometheus là pull-based, và `AddPrometheusExporter()` tự phục vụ endpoint đó khi
    /// service gọi `MapPrometheusScrapingEndpoint()` (task 12.3). AddMeter đăng ký meter của service
    /// cùng ASP.NET Core + HttpClient instrumentation để thu cả business metrics và framework metrics.
    ///
    /// Redis instrumentation chỉ được bật khi <see cref="IConnectionMultiplexer"/> đã có trong
    /// <paramref name="services"/> — nó resolve multiplexer từ DI và throw nếu thiếu. Vì check này
    /// đọc service collection tại thời điểm gọi, hãy gọi <c>AddInfrastructure</c> (hoặc bất kỳ
    /// registration nào của <see cref="IConnectionMultiplexer"/>) TRƯỚC method này.
    /// </summary>
    /// <param name="services">Service collection của service đang khởi tạo.</param>
    /// <param name="serviceName">Tên service báo cho OTel resource (ví dụ "FlashSale.SseService").</param>
    /// <param name="meterName">Tên Meter cho service (ví dụ "FlashSale.SseService"), dùng để đăng ký metrics.</param>
    /// <param name="configuration">Config để đọc OTLP endpoint.</param>
    public static IServiceCollection AddFlashSaleTelemetry(
        this IServiceCollection services,
        string serviceName,
        string meterName,
        IConfiguration configuration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(meterName);
        ArgumentNullException.ThrowIfNull(configuration);

        string otlpEndpoint = configuration["OpenTelemetry:OtlpEndpoint"] ?? DefaultOtlpEndpoint;

        // Redis instrumentation resolve IConnectionMultiplexer từ DI khi build TracerProvider.
        // PaymentService không có Redis — bật vô điều kiện sẽ làm nó chết lúc startup.
        bool hasRedis = services.Any(d => d.ServiceType == typeof(IConnectionMultiplexer));

        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(
                serviceName: serviceName,
                serviceVersion: typeof(TelemetryExtensions).Assembly.GetName().Version?.ToString()
                    ?? "1.0.0"))
            .WithTracing(tracing =>
            {
                tracing
                    .AddSource(ApiActivitySource)
                    .AddSource(WorkerActivitySource)
                    .AddSource(PaymentActivitySource)
                    .AddSource(SseActivitySource)
                    .AddSource("MassTransit")
                    .AddAspNetCoreInstrumentation(opts =>
                    {
                        opts.RecordException = true;
                        // Health probe chạy liên tục — không cần trace.
                        opts.Filter = http => !http.Request.Path.StartsWithSegments("/health");
                    })
                    .AddHttpClientInstrumentation(opts => opts.RecordException = true)
                    .AddEntityFrameworkCoreInstrumentation(opts => opts.SetDbStatementForText = true);

                if (hasRedis)
                {
                    tracing.AddRedisInstrumentation();
                }

                tracing.AddOtlpExporter(opts =>
                {
                    opts.Endpoint = new Uri(otlpEndpoint);
                    opts.Protocol = OtlpExportProtocol.Grpc;
                });
            })
            .WithMetrics(metrics =>
            {
                // Task 12.2 — metrics pipeline: service meter + ASP.NET Core + HttpClient + Prometheus
                metrics
                    .AddMeter(meterName)
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation()
                    .AddPrometheusExporter();
            });

        return services;
    }
}
