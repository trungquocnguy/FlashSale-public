using FlashSale.Application.Interfaces;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace FlashSale.Infrastructure.Redis;

/// <summary>
/// Ticket counter trên Redis: queue:seq:{campaignId} và queue:done:{campaignId}.
/// Mọi method best-effort — bắt hết exception, trả null. Xem <see cref="IQueuePositionService"/>.
/// </summary>
public class RedisQueuePositionService : IQueuePositionService
{
    // Marker chống đếm trùng chỉ cần sống lâu hơn cửa sổ redelivery của broker.
    // Retry của MassTransit ~7s; redelivery sau worker crash tính bằng phút. 2h là dư,
    // và có TTL để marker không tích tụ vô hạn sau flash sale.
    private const int _doneMarkerTtlSeconds = 7200;

    private readonly IConnectionMultiplexer _redis;
    private readonly ILogger<RedisQueuePositionService> _logger;

    private readonly string _reserveTicketScript;
    private readonly string _markDoneScript;

    public RedisQueuePositionService(
        IConnectionMultiplexer redis,
        ILogger<RedisQueuePositionService> logger)
    {
        _redis = redis;
        _logger = logger;

        _reserveTicketScript = LoadLuaScript("Redis/Scripts/queue_reserve_ticket.lua");
        _markDoneScript = LoadLuaScript("Redis/Scripts/queue_mark_done.lua");
    }

    public async Task<QueueTicket?> ReserveTicketAsync(
        Guid campaignId, CancellationToken cancellationToken = default)
    {
        try
        {
            var db = _redis.GetDatabase();

            var raw = await db.ScriptEvaluateAsync(
                _reserveTicketScript,
                [SeqKey(campaignId), DoneKey(campaignId)],
                flags: CommandFlags.DemandMaster);

            var parts = (RedisResult[]?)raw;
            if (parts is null || parts.Length < 2)
            {
                _logger.LogWarning(
                    "Unexpected reply shape from queue_reserve_ticket for Campaign {CampaignId}",
                    campaignId);
                return null;
            }

            long ticket = (long)parts[0];
            long done = (long)parts[1];

            // Kẹp sàn 1: nếu seq bị mất (Redis eviction/flush) mà done còn, hiệu số sẽ âm.
            // Trả "bạn đang ở đầu queue" vẫn tốt hơn trả số âm ra API.
            long position = Math.Max(1, ticket - done);

            _logger.LogDebug(
                "Queue ticket {Ticket} reserved for Campaign {CampaignId}, position {Position} (done {Done})",
                ticket, campaignId, position, done);

            return new QueueTicket(ticket, position);
        }
        catch (Exception ex)
        {
            // Best-effort: message đã (hoặc sắp) publish — không được biến lỗi counter thành lỗi order
            _logger.LogWarning(ex, "Failed to reserve queue ticket for Campaign {CampaignId}", campaignId);
            return null;
        }
    }

    public async Task<long?> MarkDoneAsync(
        Guid campaignId, Guid correlationId, CancellationToken cancellationToken = default)
    {
        try
        {
            var db = _redis.GetDatabase();

            long done = (long)await db.ScriptEvaluateAsync(
                _markDoneScript,
                [DoneKey(campaignId), DoneMarkerKey(campaignId, correlationId)],
                [_doneMarkerTtlSeconds],
                flags: CommandFlags.DemandMaster);

            if (done == -1)
            {
                // Retry hoặc redelivery của message đã đếm — đúng như thiết kế, không phải lỗi
                _logger.LogDebug(
                    "Queue done already counted for Correlation {CorrelationId}, Campaign {CampaignId}",
                    correlationId, campaignId);
                return null;
            }

            _logger.LogDebug(
                "Queue done incremented to {Done} for Campaign {CampaignId}, Correlation {CorrelationId}",
                done, campaignId, correlationId);

            return done;
        }
        catch (Exception ex)
        {
            // Best-effort: order đã xử lý xong — lỗi counter không được đẩy message vào retry
            _logger.LogWarning(
                ex,
                "Failed to mark queue done for Campaign {CampaignId}, Correlation {CorrelationId}",
                campaignId, correlationId);
            return null;
        }
    }

    public async Task<long?> GetDepthAsync(Guid campaignId, CancellationToken cancellationToken = default)
    {
        try
        {
            var db = _redis.GetDatabase();

            // MGET — một round trip cho cả hai counter
            var values = await db.StringGetAsync([SeqKey(campaignId), DoneKey(campaignId)]);

            long seq = ParseCounter(values.Length > 0 ? values[0] : RedisValue.Null);
            long done = ParseCounter(values.Length > 1 ? values[1] : RedisValue.Null);

            return Math.Max(0, seq - done);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read queue depth for Campaign {CampaignId}", campaignId);
            return null;
        }
    }

    private static long ParseCounter(RedisValue value)
        => value.HasValue && long.TryParse(value, out long parsed) ? parsed : 0;

    private static string SeqKey(Guid campaignId) => $"queue:seq:{campaignId}";

    private static string DoneKey(Guid campaignId) => $"queue:done:{campaignId}";

    private static string DoneMarkerKey(Guid campaignId, Guid correlationId)
        => $"queue:done:mark:{campaignId}:{correlationId}";

    private static string LoadLuaScript(string relativePath)
    {
        string assemblyDir = Path.GetDirectoryName(
            System.Reflection.Assembly.GetExecutingAssembly().Location)!;
        string scriptPath = Path.Combine(assemblyDir, relativePath);

        if (!File.Exists(scriptPath))
        {
            throw new FileNotFoundException($"Lua script not found: {scriptPath}");
        }

        return File.ReadAllText(scriptPath);
    }
}
