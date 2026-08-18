namespace FlashSale.Infrastructure.HealthChecks;

/// <summary>
/// Những dependency mà readiness của một service phải kiểm tra. Flags vì mỗi service dùng
/// một tổ hợp khác nhau — spec <c>service-observability</c> nói "as applicable", tổ hợp này
/// là chỗ "applicable" được viết thành code thay vì suy đoán từ config có sẵn key gì.
/// </summary>
[Flags]
public enum FlashSaleDependency
{
    /// <summary>PaymentService: chỉ có mock gateway in-process, không dependency ngoài nào.</summary>
    None = 0,
    Postgres = 1 << 0,
    Redis = 1 << 1,
    RabbitMq = 1 << 2
}
