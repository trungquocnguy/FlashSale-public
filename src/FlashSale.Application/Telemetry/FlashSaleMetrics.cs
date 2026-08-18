using System.Diagnostics.Metrics;

namespace FlashSale.Application.Telemetry;

/// <summary>
/// Định nghĩa 5 metrics PRD P2-2 cho FlashSale (task 12.4).
///
/// <para>
/// Meter name phải khớp với tên đã đăng ký qua AddMeter trong TelemetryExtensions,
/// nếu không metrics sẽ bị OTel bỏ qua. Mỗi service (Api, Worker, PaymentService, SseService)
/// có meter riêng và được đăng ký khi gọi AddFlashSaleTelemetry với meterName tương ứng.
/// </para>
///
/// <para>
/// <b>Ownership:</b>
/// - flashsale_queue_depth, flashsale_stock_remaining: Api (nguồn dữ liệu là Redis)
/// - flashsale_order_rate: Worker (OrderProcessingService)
/// - flashsale_error_rate: all services
/// - flashsale_request_duration: Api + PaymentService (ASP.NET Core instrumentation tự emit,
///   không cần thêm code — chỉ cần AddAspNetCoreInstrumentation đã có)
/// </para>
///
/// <para>
/// <b>Cardinality:</b> Campaign label có cardinality thấp (số campaign << 1000). Outcome/kind
/// label bounded (4-5 values). Route label bounded bởi số endpoint. KHÔNG bao giờ label với
/// userId, orderId, email — vừa PII leak vừa cardinality explosion.
/// </para>
/// </summary>
public static class FlashSaleMetrics
{
    /// <summary>Meter name cho Api service metrics.</summary>
    public const string ApiMeterName = "FlashSale.Api";

    /// <summary>Meter name cho Worker service metrics.</summary>
    public const string WorkerMeterName = "FlashSale.Worker";

    /// <summary>
    /// Meter instance cho Api. Static readonly vì Meter thread-safe và sống suốt đời process.
    /// </summary>
    public static readonly Meter ApiMeter = new(ApiMeterName);

    /// <summary>
    /// Meter instance cho Worker. Static readonly vì Meter thread-safe và sống suốt đời process.
    /// </summary>
    public static readonly Meter WorkerMeter = new(WorkerMeterName);

    // ═══════════════════════════════════════════════════════════════════════════════
    // PRD P2-2 Metrics
    // ═══════════════════════════════════════════════════════════════════════════════

    // flashsale_queue_depth và flashsale_stock_remaining KHÔNG khai ở đây.
    //
    // ObservableGauge cố định callback lúc tạo instrument — không có API nào "override
    // callback sau". Một placeholder `() => 0L` khai ở đây và một gauge cùng tên đăng ký
    // sau ở nơi khác (MetricsCollectorService, trên cùng ApiMeter) không đè lên nhau: cả
    // hai đều tồn tại, Prometheus thấy hai series cùng tên metric, một trong hai vĩnh viễn
    // báo 0. Không lỗi, không cảnh báo — chỉ là số liệu sai mà không ai biết vì sao.
    //
    // Hai gauge này được đăng ký đúng một lần, tại MetricsCollectorService.cs, cùng lúc với
    // background task nạp cache Redis cho callback đọc.

    /// <summary>
    /// flashsale_order_rate (counter, outcome label) — throughput xử lý order, phân tách theo outcome.
    /// Labels: outcome ∈ {success, sold_out, duplicate, failure}.
    /// Owner: Worker (OrderProcessingService).
    /// </summary>
    public static readonly Counter<long> OrderRate = WorkerMeter.CreateCounter<long>(
        name: "flashsale_order_rate",
        unit: "orders",
        description: "Order processing rate by outcome");

    /// <summary>
    /// flashsale_error_rate (counter, kind label) — lỗi xảy ra trong hệ thống.
    /// Labels: kind ∈ {http_5xx, consumer_fault, redis_timeout, db_error, ...}.
    /// Owner: all services.
    /// </summary>
    public static readonly Counter<long> ErrorRate = ApiMeter.CreateCounter<long>(
        name: "flashsale_error_rate",
        unit: "errors",
        description: "Error rate by kind");

    /// <summary>
    /// flashsale_error_rate counter cho Worker (cùng tên metric, khác meter).
    /// </summary>
    public static readonly Counter<long> WorkerErrorRate = WorkerMeter.CreateCounter<long>(
        name: "flashsale_error_rate",
        unit: "errors",
        description: "Error rate by kind");

    // ═══════════════════════════════════════════════════════════════════════════════
    // Label keys (tag names)
    // ═══════════════════════════════════════════════════════════════════════════════

    public const string CampaignLabel = "campaign_id";
    public const string OutcomeLabel = "outcome";
    public const string KindLabel = "kind";
    public const string RouteLabel = "route";
    public const string StatusLabel = "status";

    // Outcome values cho order_rate
    public const string OutcomeReserved = "reserved";
    public const string OutcomeSoldOut = "sold_out";
    public const string OutcomeDuplicate = "duplicate";
    public const string OutcomeFailure = "failure";

    // Error kind values (extensible)
    public const string ErrorHttp5xx = "http_5xx";
    public const string ErrorConsumerFault = "consumer_fault";
    public const string ErrorRedisTimeout = "redis_timeout";
    public const string ErrorDbError = "db_error";
    public const string ErrorPaymentGatewayTimeout = "payment_gateway_timeout";

    // ═══════════════════════════════════════════════════════════════════════════════
    // Request duration histogram (task 12.4)
    // ═══════════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// flashsale_request_duration — HTTP request duration histogram (seconds).
    /// Labels: route (endpoint pattern), status (HTTP status code).
    /// Owner: Api, PaymentService, SseService (via RequestMetricsMiddleware).
    /// </summary>
    public static readonly Histogram<double> RequestDuration = ApiMeter.CreateHistogram<double>(
        name: "flashsale_request_duration",
        unit: "s",
        description: "HTTP request duration in seconds");
}
