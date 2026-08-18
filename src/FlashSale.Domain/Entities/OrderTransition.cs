using FlashSale.Domain.Enums;

namespace FlashSale.Domain.Entities;

public class OrderTransition
{
    public Guid Id { get; private set; }
    public Guid OrderId { get; private set; }
    public OrderStatus? FromStatus { get; private set; }
    public OrderStatus ToStatus { get; private set; }
    public string TriggeredBy { get; private set; } = null!;
    public string? Reason { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    private OrderTransition() { }

    public static OrderTransition Create(
        Guid orderId,
        OrderStatus? fromStatus,
        OrderStatus toStatus,
        string triggeredBy,
        string? reason = null)
    {
        return new OrderTransition
        {
            Id = Guid.NewGuid(),
            OrderId = orderId,
            FromStatus = fromStatus,
            ToStatus = toStatus,
            TriggeredBy = triggeredBy,
            Reason = reason,
            CreatedAt = DateTimeOffset.UtcNow
        };
    }
}
