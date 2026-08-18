using FlashSale.Application.Interfaces;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace FlashSale.Infrastructure.Redis;

/// <summary>
/// Whitelist trên Redis set <c>whitelist:{campaignId}</c>. Xem <see cref="IWhitelistService"/>.
/// </summary>
public class RedisWhitelistService(
    IConnectionMultiplexer multiplexer,
    ILogger<RedisWhitelistService> logger) : IWhitelistService
{
    private readonly IDatabase _db = multiplexer.GetDatabase();

    public async Task AddAsync(Guid campaignId, Guid userId, CancellationToken cancellationToken = default)
    {
        // KHÔNG bọc try/catch ở đây: AddAsync chạy trong endpoint register, nơi Redis lỗi
        // PHẢI nổi lên thành 5xx. Nếu swallow, DB có row registration nhưng Redis không có
        // whitelist entry → user đã đăng ký nhưng vĩnh viễn enqueue ở normal priority,
        // và không ai biết. Fail loud để retry/alert xử lý được.
        bool added = await _db.SetAddAsync(BuildKey(campaignId), userId.ToString());

        logger.LogInformation(
            "Whitelist SADD {Result} — Campaign {CampaignId}, User {UserId}",
            added ? "added" : "already present", campaignId, userId);
    }

    public async Task<bool> IsWhitelistedAsync(
        Guid campaignId, Guid userId, CancellationToken cancellationToken = default)
    {
        try
        {
            bool isMember = await _db.SetContainsAsync(BuildKey(campaignId), userId.ToString());

            logger.LogDebug(
                "Whitelist check — Campaign {CampaignId}, User {UserId}, IsMember {IsMember}",
                campaignId, userId, isMember);

            return isMember;
        }
        catch (Exception ex)
        {
            // Degrade sang normal priority, KHÔNG throw: mất thứ tự ưu tiên còn hơn 500
            // cho mọi request khi Redis chập. Xem IWhitelistService.
            logger.LogWarning(
                ex,
                "Whitelist lookup failed — degrading to normal priority. Campaign {CampaignId}, User {UserId}",
                campaignId, userId);

            return false;
        }
    }

    private static string BuildKey(Guid campaignId) => $"whitelist:{campaignId}";
}
