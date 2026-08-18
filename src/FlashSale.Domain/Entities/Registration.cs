using FlashSale.Domain.Exceptions;

namespace FlashSale.Domain.Entities;

/// <summary>
/// Pre-sale registration. Durable audit record của việc user đăng ký trước cho campaign.
/// Hot path đọc Redis set <c>whitelist:{campaignId}</c> chứ không đọc bảng này.
/// Không có lifecycle — row tồn tại hoặc không; UNIQUE (user_id, campaign_id) đảm bảo idempotency.
/// </summary>
public class Registration
{
    public Guid Id { get; private set; }
    public Guid UserId { get; private set; }
    public Guid CampaignId { get; private set; }
    public DateTimeOffset RegisteredAt { get; private set; }

    private Registration() { }

    public static Registration Create(Guid userId, Guid campaignId)
    {
        if (userId == Guid.Empty)
        {
            throw new DomainException("UserId cannot be empty");
        }

        if (campaignId == Guid.Empty)
        {
            throw new DomainException("CampaignId cannot be empty");
        }

        return new Registration
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            CampaignId = campaignId,
            RegisteredAt = DateTimeOffset.UtcNow
        };
    }
}
