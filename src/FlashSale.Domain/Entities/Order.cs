using FlashSale.Domain.Enums;
using FlashSale.Domain.Exceptions;

namespace FlashSale.Domain.Entities;

public class Order
{
    public Guid Id { get; private set; }
    public Guid UserId { get; private set; }
    public Guid CampaignId { get; private set; }
    public OrderStatus Status { get; private set; }
    public decimal LockedPrice { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    // Phase 2 — payment extension tracking
    public bool Extended { get; private set; }
    public DateTimeOffset? ConfirmedAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }
    public string? CancelReason { get; private set; }

    // Phase 2 — Payment attempt counter (dùng cho idempotency key)
    public int PaymentAttemptCount { get; private set; }

    // Phase 2 — Nguồn order: normal queue hay waitlist re-offer
    public bool FromWaitlist { get; private set; }

    /// <summary>
    /// Shard stock THẬT đã bị trừ cho order này, do <c>DecrementStockAsync</c> trả về.
    ///
    /// <para>
    /// Vì sao phải lưu thay vì tính lại: rollback route theo <c>hash(userId) % shardCount</c>,
    /// nhưng cross-shard fallback (PRD DD-1) cho phép trừ ở shard KHÁC shard hash khi shard
    /// hash rỗng. Rollback vào shard hash khi đó cộng stock vào sai chỗ — một shard phình
    /// lên, shard bị trừ hụt vĩnh viễn, và tổng stock không còn khớp hàng thật (oversell).
    /// </para>
    ///
    /// <para>
    /// Bắt buộc lưu trên entity vì hai đường rollback — <c>OrderExpiryConsumer</c> và
    /// <c>PaymentProcessingService</c> — chạy nhiều phút sau, ở process khác, và chỉ có
    /// <c>order</c> trong tay.
    /// </para>
    ///
    /// <para>
    /// Nullable: order tạo trước migration này không có giá trị. Đường rollback fallback
    /// về shard hash khi null — đúng hành vi cũ, vì các order đó cũng được trừ theo hash.
    /// </para>
    /// </summary>
    public int? StockShardId { get; private set; }

    // EF Core cần parameterless constructor (private)
    private Order() { }

    // Factory method — encapsulate creation logic
    public static Order Create(
        Guid userId,
        Guid campaignId,
        decimal lockedPrice,
        bool fromWaitlist = false,
        int? stockShardId = null)
    {
        if (userId == Guid.Empty)
        {
            throw new DomainException("UserId cannot be empty");
        }

        if (campaignId == Guid.Empty)
        {
            throw new DomainException("CampaignId cannot be empty");
        }

        if (lockedPrice <= 0)
        {
            throw new DomainException("LockedPrice must be positive");
        }

        return new Order
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            CampaignId = campaignId,
            Status = OrderStatus.Reserved,
            LockedPrice = lockedPrice,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            CreatedAt = DateTimeOffset.UtcNow,
            Extended = false,
            PaymentAttemptCount = 0,
            FromWaitlist = fromWaitlist,
            StockShardId = stockShardId
        };
    }

    public bool IsExpired() => DateTimeOffset.UtcNow > ExpiresAt;

    public bool IsExpired(DateTimeOffset utcNow) => utcNow > ExpiresAt;

    // ─── Phase 2: State machine ──────────────────────────────────────
    //
    // Valid transitions (HLD Diagram 6):
    //   RESERVED  → PAYING       (user submit payment)
    //   RESERVED  → CANCELLED    (expiry 5min, admin cancel)
    //   PAYING    → CONFIRMED    (payment gateway success)
    //   PAYING    → CANCELLED    (payment fail, timeout 7min max)
    //
    // Final states: CONFIRMED, CANCELLED — không được transition ra khỏi.
    public bool CanTransitionTo(OrderStatus newStatus) => (Status, newStatus) switch
    {
        (OrderStatus.Reserved, OrderStatus.Paying) => true,
        (OrderStatus.Reserved, OrderStatus.Cancelled) => true,
        (OrderStatus.Paying, OrderStatus.Confirmed) => true,
        (OrderStatus.Paying, OrderStatus.Cancelled) => true,
        _ => false
    };

    /// <summary>
    /// Atomic transition. Returns OrderTransition audit entry (caller INSERT vào DB).
    /// Throw DomainException nếu transition invalid.
    /// </summary>
    public OrderTransition TransitionTo(OrderStatus newStatus, string triggeredBy, string? reason = null)
    {
        if (!CanTransitionTo(newStatus))
        {
            throw new DomainException(
                $"Invalid transition from {Status} to {newStatus} for order {Id}");
        }

        var fromStatus = Status;
        Status = newStatus;

        switch (newStatus)
        {
            case OrderStatus.Confirmed:
                ConfirmedAt = DateTimeOffset.UtcNow;
                break;
            case OrderStatus.Cancelled:
                CancelledAt = DateTimeOffset.UtcNow;
                CancelReason = reason;
                break;
        }

        return OrderTransition.Create(Id, fromStatus, newStatus, triggeredBy, reason);
    }

    /// <summary>
    /// Extend expiry by 2 minutes. Chỉ cho phép 1 lần duy nhất.
    /// Return true nếu extend thành công, false nếu đã extend.
    /// </summary>
    public bool TryExtend()
    {
        if (Extended)
        {
            return false;
        }

        Extended = true;
        ExpiresAt = ExpiresAt.AddMinutes(2);
        return true;
    }

    public int IncrementPaymentAttempt()
    {
        PaymentAttemptCount += 1;
        return PaymentAttemptCount;
    }
}
