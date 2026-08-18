using FlashSale.Domain.Enums;

namespace FlashSale.Domain.Entities;

public class CampaignTransition
{
    public Guid Id { get; private set; }
    public Guid CampaignId { get; private set; }
    public CampaignStatus? FromStatus { get; private set; }
    public CampaignStatus ToStatus { get; private set; }
    public string TriggeredBy { get; private set; } = null!;
    public string? Reason { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    private CampaignTransition() { }

    public static CampaignTransition Create(
        Guid campaignId,
        CampaignStatus? fromStatus,
        CampaignStatus toStatus,
        string triggeredBy,
        string? reason = null)
    {
        return new CampaignTransition
        {
            Id = Guid.NewGuid(),
            CampaignId = campaignId,
            FromStatus = fromStatus,
            ToStatus = toStatus,
            TriggeredBy = triggeredBy,
            Reason = reason,
            CreatedAt = DateTimeOffset.UtcNow
        };
    }
}