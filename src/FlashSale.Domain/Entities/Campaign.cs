using FlashSale.Domain.Enums;
using FlashSale.Domain.Exceptions;

namespace FlashSale.Domain.Entities;

public class Campaign
{
    public Guid Id { get; private set; }
    public string Name { get; private set; } = null!;
    public CampaignStatus Status { get; private set; }
    public decimal Price { get; private set; }
    public int InitialStock { get; private set; }
    public int MaxPerUser { get; private set; }
    public int ShardCount { get; private set; }
    public DateTimeOffset StartsAt { get; private set; }
    public DateTimeOffset EndsAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    private Campaign() { }

    public static Campaign Create(
        string name, decimal price, int initialStock,
        int maxPerUser, int shardCount,
        DateTimeOffset startsAt, DateTimeOffset endsAt)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new DomainException("Campaign name is required");
        }
        if (price <= 0)
        {
            throw new DomainException("Price must be positive");
        }
        if (initialStock <= 0)
        {
            throw new DomainException("InitialStock must be positive");
        }
        if (maxPerUser <= 0)
        {
            throw new DomainException("MaxPerUser must be positive");
        }
        if (shardCount <= 0)
        {
            throw new DomainException("ShardCount must be positive");
        }
        if (endsAt <= startsAt)
        {
            throw new DomainException("EndsAt must be after StartsAt");
        }

        return new Campaign
        {
            Id = Guid.NewGuid(),
            Name = name,
            Status = CampaignStatus.Scheduled,
            Price = price,
            InitialStock = initialStock,
            MaxPerUser = maxPerUser,
            ShardCount = shardCount,
            StartsAt = startsAt,
            EndsAt = endsAt,
            CreatedAt = DateTimeOffset.UtcNow
        };
    }

    public bool IsActive()
    {
        return IsActive(DateTimeOffset.UtcNow);
    }

    public bool IsActive(DateTimeOffset utcNow)
    {
        return Status == CampaignStatus.Active &&
               utcNow >= StartsAt &&
               utcNow <= EndsAt;
    }

    // ─── Phase 2: State machine (PRD P1-11) ──────────────────────────
    //
    // Valid transitions:
    //   SCHEDULED → READY | ACTIVE | CANCELLED
    //   READY     → ACTIVE | CANCELLED
    //   ACTIVE    → SOLD_OUT | ENDED | PAUSED | CANCELLED
    //   SOLD_OUT  → ENDED | CANCELLED
    //   PAUSED    → ACTIVE | ENDED | CANCELLED
    //
    // Final states: ENDED, CANCELLED — không transition ra khỏi.
    //
    // PAUSED PHẢI quay lại được ACTIVE: pause một chiều thì emergency-pause của on-call
    // (PRD:211) thành cửa một chiều, campaign không cứu được nữa.
    //
    // Cùng shape với Order.CanTransitionTo / Order.TransitionTo (Order.cs:77-113):
    // guard trả bool, TransitionTo mutate + trả audit row cho caller INSERT.
    public bool CanTransitionTo(CampaignStatus newStatus) => (Status, newStatus) switch
    {
        (CampaignStatus.Scheduled, CampaignStatus.Ready) => true,
        (CampaignStatus.Scheduled, CampaignStatus.Active) => true,
        (CampaignStatus.Scheduled, CampaignStatus.Cancelled) => true,
        (CampaignStatus.Ready, CampaignStatus.Active) => true,
        (CampaignStatus.Ready, CampaignStatus.Cancelled) => true,
        (CampaignStatus.Active, CampaignStatus.SoldOut) => true,
        (CampaignStatus.Active, CampaignStatus.Ended) => true,
        (CampaignStatus.Active, CampaignStatus.Paused) => true,
        (CampaignStatus.Active, CampaignStatus.Cancelled) => true,
        (CampaignStatus.SoldOut, CampaignStatus.Ended) => true,
        (CampaignStatus.SoldOut, CampaignStatus.Cancelled) => true,
        (CampaignStatus.Paused, CampaignStatus.Active) => true,
        (CampaignStatus.Paused, CampaignStatus.Ended) => true,
        (CampaignStatus.Paused, CampaignStatus.Cancelled) => true,
        _ => false
    };

    /// <summary>
    /// Actor mặc định cho transition do hệ thống tự kích hoạt. Transition do người vận hành
    /// PHẢI truyền danh tính thật vào <c>triggeredBy</c> (PRD P1-11).
    /// </summary>
    public const string SystemActor = "system";

    /// <summary>
    /// Đổi status + trả về <see cref="CampaignTransition"/> để caller INSERT (PRD P1-11:
    /// mỗi transition phải có audit ai/khi nào/vì sao).
    /// Throw <see cref="DomainException"/> nếu transition không hợp lệ — status giữ nguyên.
    ///
    /// <para>
    /// Audit row được TRẢ VỀ chứ không tự ghi: entity không biết gì về DB. Caller nên đẩy
    /// nó qua <c>ICampaignRepository.ApplyTransitionAsync</c> để status và audit cùng một
    /// transaction — đúng cách <c>Order.TransitionTo</c> +
    /// <c>IOrderRepository.ApplyTransitionAsync</c> đang làm.
    /// </para>
    /// </summary>
    public CampaignTransition TransitionTo(
        CampaignStatus newStatus, string triggeredBy = SystemActor, string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(triggeredBy))
        {
            // Audit row không có actor thì không trả lời được "ai đổi" — vô dụng đúng nửa
            // yêu cầu của P1-11.
            throw new DomainException("TriggeredBy is required for a campaign transition");
        }

        if (!CanTransitionTo(newStatus))
        {
            throw new DomainException(
                $"Invalid transition from {Status} to {newStatus} for campaign {Id}");
        }

        var fromStatus = Status;
        Status = newStatus;

        return CampaignTransition.Create(Id, fromStatus, newStatus, triggeredBy, reason);
    }

    public CampaignTransition MarkReady(string triggeredBy = SystemActor, string? reason = null)
        => TransitionTo(CampaignStatus.Ready, triggeredBy, reason);

    public CampaignTransition Activate(string triggeredBy = SystemActor, string? reason = null)
        => TransitionTo(CampaignStatus.Active, triggeredBy, reason);

    public CampaignTransition MarkSoldOut(string triggeredBy = SystemActor, string? reason = null)
        => TransitionTo(CampaignStatus.SoldOut, triggeredBy, reason);

    public CampaignTransition End(string triggeredBy = SystemActor, string? reason = null)
        => TransitionTo(CampaignStatus.Ended, triggeredBy, reason);

    public CampaignTransition Pause(string triggeredBy = SystemActor, string? reason = null)
        => TransitionTo(CampaignStatus.Paused, triggeredBy, reason);

    public CampaignTransition Cancel(string triggeredBy = SystemActor, string? reason = null)
        => TransitionTo(CampaignStatus.Cancelled, triggeredBy, reason);
}
