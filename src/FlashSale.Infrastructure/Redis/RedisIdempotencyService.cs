using FlashSale.Application.Interfaces;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace FlashSale.Infrastructure.Redis;

public class RedisIdempotencyService(IConnectionMultiplexer multiplexer,
    ILogger<RedisIdempotencyService> logger) : IIdempotencyService
{
    private readonly IDatabase _db = multiplexer.GetDatabase();

    public async Task<bool> TryAcquireLockAsync(Guid campaignId, Guid userId, TimeSpan ttl)
    {
        string key = BuildKey(campaignId, userId);

        // SET NX EX — atomic: chỉ set nếu key chưa tồn tại
        bool acquired = await _db.StringSetAsync(key, "1", ttl, When.NotExists);

        logger.LogDebug(
        "Idempotency lock {Result}. Key={Key} TTL={TTL}s",
        acquired ? "acquired" : "already exists", key, ttl.TotalSeconds);

        return acquired;
    }

    public async Task ReleaseLockAsync(Guid campaignId, Guid userId)
    {
        string key = BuildKey(campaignId, userId);
        await _db.KeyDeleteAsync(key);

        logger.LogDebug("Idempotency lock released. Key={Key}", key);
    }

    public async Task StoreTicketAsync(Guid campaignId, Guid userId, long ticket, TimeSpan ttl)
    {
        string key = BuildTicketKey(campaignId, userId);
        await _db.StringSetAsync(key, ticket, ttl);

        logger.LogDebug("Ticket {Ticket} stored for User {UserId}, Campaign {CampaignId}, TTL {TTL}s",
            ticket, userId, campaignId, ttl.TotalSeconds);
    }

    public async Task<long?> GetTicketAsync(Guid campaignId, Guid userId)
    {
        string key = BuildTicketKey(campaignId, userId);
        var value = await _db.StringGetAsync(key);

        if (!value.HasValue || !long.TryParse(value, out long ticket))
        {
            return null;
        }

        return ticket;
    }

    private static string BuildKey(Guid campaignId, Guid userId)
        => $"enqueued:{campaignId}:{userId}";

    private static string BuildTicketKey(Guid campaignId, Guid userId)
        => $"ticket:{campaignId}:{userId}";
}
