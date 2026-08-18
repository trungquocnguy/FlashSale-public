using System.Diagnostics;

namespace FlashSale.Application.Telemetry;

/// <summary>
/// <see cref="ActivitySource"/> cho các stage nghiệp vụ của pipeline xử lý order (task 9.4,
/// <c>Phase-2_Manual.md:1114-1120</c>).
///
/// <para>
/// <b>Vì sao ở Application chứ không ở Infrastructure cạnh <c>TelemetryExtensions</c>.</b> Ba
/// stage mà spec <c>service-observability</c> § "Business spans on the order pipeline" đòi —
/// stock decrement, order creation, event publication — nằm trong
/// <c>OrderProcessingService.ProcessAsync</c>, tức trong project này. Application KHÔNG
/// reference Infrastructure (chiều ngược lại), nên source phải ở đây; đổi lại
/// <c>TelemetryExtensions.WorkerActivitySource</c> trỏ vào <see cref="ActivitySourceName"/>
/// thay vì giữ một chuỗi thứ hai. Hai hằng số cùng giá trị là hai hằng số có thể trôi khỏi
/// nhau, và khi trôi thì <c>AddSource</c> đăng ký một tên còn span phát ra dưới tên khác —
/// trace mất span mà không có lỗi nào.
/// </para>
///
/// <para>
/// <b>Tên là "FlashSale.Worker" dù class ở Application.</b> Tên ActivitySource là tên thứ mà
/// operator nhìn trong Jaeger, không phải tên assembly. Ba stage này chỉ chạy trong Worker
/// (<c>ProcessAsync</c> có một call site production duy nhất: <c>OrderProcessingConsumer</c>),
/// nên "FlashSale.Worker" là thứ đúng để hiện ra.
/// </para>
///
/// <para>
/// <b>Span nằm dưới span consume của MassTransit, không phải root.</b> MassTransit 8 tự tạo
/// activity cho mỗi lần consume và propagate trace context qua header của message, nên ba span
/// này thành con của nó — đó là cách một enqueue từ Api hiện ra thành một trace liền mạch
/// Api → RabbitMQ → Worker.
/// </para>
/// </summary>
public static class OrderPipelineTelemetry
{
    /// <summary>
    /// Tên ActivitySource. Phải khớp với tên được <c>AddSource</c> trong
    /// <c>TelemetryExtensions.AddFlashSaleTelemetry</c>, nếu không span sẽ bị OTel bỏ qua.
    /// </summary>
    public const string ActivitySourceName = "FlashSale.Worker";

    /// <summary>Span đo Lua script DECR stock.</summary>
    public const string StockDecrementSpan = "StockDecrement";

    /// <summary>Span đo INSERT order vào Postgres.</summary>
    public const string CreateOrderSpan = "CreateOrder";

    /// <summary>Span đo schedule expiry (AMQP) + publish SSE event.</summary>
    public const string PublishEventsSpan = "PublishEvents";

    /// <summary>
    /// Static readonly: <see cref="ActivitySource"/> thread-safe và ý định là sống suốt đời
    /// process. Tạo mới mỗi lần gọi sẽ làm listener của OTel phải attach lại liên tục.
    /// </summary>
    public static readonly ActivitySource Source = new(ActivitySourceName);

    // ─── Tag key ──────────────────────────────────────────────────────────────────
    // Prefix "flashsale." theo quy ước OTel cho attribute riêng của ứng dụng, để không đụng
    // tên attribute semantic-convention mà instrumentation khác đã dùng.
    //
    // KHÔNG có tag userId, có chủ đích: order id đủ để tra ra user trong bảng orders, còn
    // trace được export sang một hệ thống ngoài process với retention và quyền truy cập riêng.
    // PRD:280 cấm log thông tin nhận dạng, và tag của span cũng là log.

    public const string CampaignIdTag = "flashsale.campaign_id";
    public const string OrderIdTag = "flashsale.order_id";
    public const string ShardCountTag = "flashsale.shard_count";
    public const string StockSuccessTag = "flashsale.stock.decremented";
    public const string StockRemainingTag = "flashsale.stock.remaining";
    public const string FromWaitlistTag = "flashsale.from_waitlist";
}
