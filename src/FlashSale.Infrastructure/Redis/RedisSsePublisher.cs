using FlashSale.Application.DTOs;
using FlashSale.Application.Interfaces;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace FlashSale.Infrastructure.Redis;

public class RedisSsePublisher(
    IConnectionMultiplexer redis,
    ILogger<RedisSsePublisher> logger
) : ISsePublisher
{
    public async Task PublishAsync(Guid userId, object payload, CancellationToken cancellationToken = default)
    {
        var channel = RedisChannel.Literal($"sse:{userId}");

        // Shape envelope nằm ở SseEnvelope (Application) để endpoint SSE — nó tự ghi frame
        // `connected`/`heartbeat` KHÔNG đi qua Redis — dùng chung đúng một hàm, thay vì hai
        // bản copy có thể trôi khỏi nhau. Output không đổi so với bản inline trước đó.
        string json = SseEnvelope.Serialize(payload);

        try
        {
            long received = await redis.GetSubscriber().PublishAsync(channel, json);
            logger.LogDebug(
                "Published SSE event to {Channel}, {Received} subscribers received",
                channel, received);
        }
        catch (Exception ex)
        {
            // Best-effort: không throw — SSE là ephemeral, consumer sẽ reconnect + query state
            logger.LogWarning(ex, "Failed to publish SSE event to {Channel}", channel);
        }
    }
}