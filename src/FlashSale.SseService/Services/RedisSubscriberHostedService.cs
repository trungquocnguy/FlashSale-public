using StackExchange.Redis;

namespace FlashSale.SseService.Services;

/// <summary>
/// Hosted service subscribe vào pattern <c>sse:*</c> của Redis Pub/Sub.
/// Khi có message → parse userId từ tên channel → broadcast qua <see cref="ConnectionRegistry"/>.
///
/// 1 pattern subscription duy nhất cho toàn bộ service — hiệu quả hơn subscribe per user.
/// Publisher tương ứng là <c>RedisSsePublisher</c>, publish tới channel literal <c>sse:{userId}</c>.
///
/// Best-effort giống publisher: message handler không bao giờ throw ra ngoài — log rồi tiếp tục,
/// vì SSE là ephemeral (client reconnect + query lại state).
/// </summary>
public sealed class RedisSubscriberHostedService(
    IConnectionMultiplexer redis,
    ConnectionRegistry registry,
    ILogger<RedisSubscriberHostedService> logger) : IHostedService
{
    private const string _channelPrefix = "sse:";

    private readonly CancellationTokenSource _stopping = new();

    private ChannelMessageQueue? _queue;

    /// <summary>Subscribe vào <c>sse:*</c> và gắn message handler.</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var subscriber = redis.GetSubscriber();
        var pattern = RedisChannel.Pattern($"{_channelPrefix}*");

        _queue = await subscriber.SubscribeAsync(pattern);
        _queue.OnMessage(HandleMessageAsync);

        logger.LogInformation("Subscribed to Redis pattern {Pattern}", $"{_channelPrefix}*");
    }

    /// <summary>Unsubscribe và huỷ mọi broadcast đang dở.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync();

        if (_queue is not null)
        {
            await _queue.UnsubscribeAsync();
            _queue = null;
        }

        _stopping.Dispose();

        logger.LogInformation("Unsubscribed from Redis pattern {Pattern}", $"{_channelPrefix}*");
    }

    private async Task HandleMessageAsync(ChannelMessage message)
    {
        try
        {
            // Channel format: "sse:{userId}" — publisher dùng RedisChannel.Literal($"sse:{userId}")
            string? channel = message.Channel.ToString();

            if (channel is null
                || !channel.StartsWith(_channelPrefix, StringComparison.Ordinal)
                || !Guid.TryParse(channel[_channelPrefix.Length..], out var userId))
            {
                logger.LogWarning("Malformed SSE channel {Channel} — dropping message", channel);
                return;
            }

            string? payload = message.Message;

            if (string.IsNullOrEmpty(payload))
            {
                logger.LogWarning("Empty SSE payload on {Channel} — dropping message", channel);
                return;
            }

            if (registry.GetUserConnectionCount(userId) == 0)
            {
                // Bình thường: user này đang connect vào instance khác, hoặc chưa mở stream.
                logger.LogDebug("No local SSE connection for user {UserId} — dropping message", userId);
                return;
            }

            // Forward raw JSON y nguyên — registry ghi thẳng vào "data: {payload}\n\n",
            // không deserialize/re-serialize để tránh đổi shape của envelope.
            await registry.BroadcastAsync(userId, payload, _stopping.Token);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            // Service đang shutdown — không phải lỗi.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to dispatch SSE message from {Channel}", message.Channel.ToString());
        }
    }
}
