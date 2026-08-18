namespace FlashSale.Infrastructure.Messaging;

/// <summary>
/// Định nghĩa DUY NHẤT của topology delay expiry (design Decision 5 — TTL+DLX, KHÔNG dùng
/// plugin <c>x-delayed-message</c>).
///
/// <para>
/// Tên queue và TTL nằm ở đây thay vì rải trong <see cref="ExpiryTopologyDeclarer"/> và
/// <see cref="RabbitMqExpirySchedulerService"/>: bên khai báo và bên gửi phải nói về cùng một
/// queue với cùng một TTL. Queue argument của RabbitMQ là bất biến, nên hai magic string lệch
/// nhau không cho lỗi biên dịch mà cho một <c>precondition_failed</c> lúc chạy — hoặc tệ hơn,
/// một queue thứ hai không ai consume.
/// </para>
/// </summary>
public static class ExpiryTopology
{
    /// <summary>
    /// Exchange đích của DLX. Trùng tên queue của <c>OrderExpiryConsumer</c> (kebab-case của
    /// <c>OrderExpiryConsumer</c>), nên message hết TTL dead-letter vào đúng consumer thật.
    /// </summary>
    public const string ExchangeName = "order-expiry";

    public const string Delay5MinQueue = "order-expiry-delay-5min";
    public const string Delay2MinQueue = "order-expiry-delay-2min";
    public const string DelayNowQueue = "order-expiry-delay-now";

    /// <summary>
    /// Ba delay queue: tên → TTL (ms). <c>-now</c> có TTL 0 = dead-letter ngay, dùng cho
    /// trường hợp <c>ScheduledFor</c> đã ở quá khứ.
    /// </summary>
    public static readonly (string Queue, int TtlMs)[] DelayQueues =
    [
        (Delay5MinQueue, 300_000),
        (Delay2MinQueue, 120_000),
        (DelayNowQueue, 0)
    ];
}
