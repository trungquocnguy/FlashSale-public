using FlashSale.Application.Interfaces;
using FlashSale.Application.DTOs;
using FlashSale.Domain.Enums;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace FlashSale.Infrastructure.Redis;

// PRD DD-1: user route theo hash(userId) % shardCount, không theo shard nào còn hàng.
// InitializeStockAsync rải remainder đều để giảm skew; stock_decrement.lua có cross-shard
// fallback để đóng hẳn lỗ hổng — xem doc-comment DecrementStockAsync bên dưới.
public class RedisStockService : IStockService
{
    private readonly IConnectionMultiplexer _redis;
    private readonly ILogger<RedisStockService> _logger;

    // Lưu script text — ScriptEvaluateAsync(string) tự EVALSHA + fallback EVAL khi NOSCRIPT
    private readonly string _decrementScript;
    private readonly string _rollbackScript;
    private readonly string _checkSoldOutScript;

    public RedisStockService(
        IConnectionMultiplexer redis,
        ILogger<RedisStockService> logger)
    {
        _redis = redis;
        _logger = logger;

        _decrementScript = LoadLuaScript("Redis/Scripts/stock_decrement.lua");
        _rollbackScript = LoadLuaScript("Redis/Scripts/stock_rollback.lua");
        _checkSoldOutScript = LoadLuaScript("Redis/Scripts/check_sold_out.lua");
    }

    public async Task<int> InitializeStockAsync(Guid campaignId, int totalStock, int shardCount)
    {
        var db = _redis.GetDatabase();

        int baseAmount = totalStock / shardCount;
        int remainder = totalStock % shardCount;

        var tasks = new List<Task>();
        for (int i = 0; i < shardCount; i++)
        {
            // Rải phần dư sang các shard ĐẦU, mỗi shard tối đa +1 — KHÔNG dồn hết vào shard cuối.
            //
            // Cách cũ (`i == shardCount - 1 ? remainder : 0`) cho phân bố lệch tối đa: với
            // stock=3, shardCount=4 nó tạo [0,0,0,3], nên 3 trong 4 shard rỗng ngay từ đầu.
            // DecrementStockAsync route theo hash(userId) % shardCount, nên 75% người mua rơi
            // vào shard rỗng và bị báo hết hàng trong khi hàng vẫn còn (PRD DD-1).
            //
            // Cách này cho [1,1,1,0] — chênh lệch giữa shard cao nhất và thấp nhất luôn <= 1.
            // Nó KHÔNG tự giải quyết DD-1: stock=1 vẫn cho [1,0,0,0]. Cross-shard fallback
            // trong stock_decrement.lua mới là phần đóng lỗ hổng đó; đây chỉ là giảm tần suất.
            int shardStock = baseAmount + (i < remainder ? 1 : 0);
            string key = GetShardKey(campaignId, i);
            tasks.Add(db.StringSetAsync(key, shardStock));
        }

        tasks.Add(db.StringSetAsync($"campaign:{campaignId}:status", "ACTIVE"));

        await Task.WhenAll(tasks);

        _logger.LogInformation(
            "Stock initialized for Campaign {CampaignId}: {TotalStock} across {ShardCount} shards",
            campaignId, totalStock, shardCount);

        return totalStock;
    }

    /// <summary>
    /// Trừ stock, ưu tiên shard suy từ <c>hash(userId)</c>; nếu shard đó rỗng thì thử các
    /// shard còn lại (cross-shard fallback, PRD DD-1).
    ///
    /// <para>
    /// Trả về <c>ShardId</c> là shard THẬT đã bị trừ — caller PHẢI lưu nó vào
    /// <c>Order.StockShardId</c>, vì <see cref="RollbackStockAsync"/> không có cách nào
    /// suy lại được khi fallback đã đổi shard.
    /// </para>
    ///
    /// <para>
    /// Hash routing vẫn giữ: chỉ khi shard ưu tiên rỗng mới quét sang shard khác, nên
    /// phần lớn request đi đúng shard cũ và tính cục bộ của DD-1 không mất.
    /// </para>
    /// </summary>
    public async Task<StockDecrementResult> DecrementStockAsync(
        Guid campaignId, Guid userId, int shardCount)
    {
        var db = _redis.GetDatabase();

        int preferredShardId = Math.Abs(userId.GetHashCode()) % shardCount;

        // Script cần MỌI shard key để fallback quét được, không chỉ shard ưu tiên.
        var shardKeys = new RedisKey[shardCount];
        for (int i = 0; i < shardCount; i++)
        {
            shardKeys[i] = GetShardKey(campaignId, i);
        }

        _logger.LogDebug(
            "Decrementing stock — Campaign {CampaignId}, User {UserId}, Preferred shard {ShardId}",
            campaignId, userId, preferredShardId);

        // ScriptEvaluateAsync(string) handles EVALSHA + EVAL fallback on NOSCRIPT.
        // Lua trả { remaining, shardIndex } — index 1-based khi truyền vào, 0-based khi trả về.
        var raw = (RedisValue[])(await db.ScriptEvaluateAsync(
            _decrementScript,
            shardKeys,
            [preferredShardId + 1],
            flags: CommandFlags.DemandMaster))!;

        int remaining = (int)raw[0];
        int decrementedShardId = (int)raw[1];

        if (remaining == -1)
        {
            _logger.LogInformation(
                "Stock empty on ALL {ShardCount} shards for Campaign {CampaignId}",
                shardCount, campaignId);

            await CheckAndSetSoldOutAsync(db, campaignId, shardCount);

            return StockDecrementResult.Failed();
        }

        if (decrementedShardId != preferredShardId)
        {
            // Đáng log ở Information: nó cho biết phân bố đang lệch tới mức phải fallback.
            // Nếu dòng này xuất hiện dày, shardCount đang quá lớn so với stock.
            _logger.LogInformation(
                "Cross-shard fallback — Campaign {CampaignId}, preferred shard {Preferred} empty, "
                + "decremented shard {Actual} instead, Remaining {Remaining}",
                campaignId, preferredShardId, decrementedShardId, remaining);
        }
        else
        {
            _logger.LogInformation(
                "Stock decremented — Campaign {CampaignId}, Shard {ShardId}, Remaining {Remaining}",
                campaignId, decrementedShardId, remaining);
        }

        if (remaining == 0)
        {
            await CheckAndSetSoldOutAsync(db, campaignId, shardCount);
        }

        return StockDecrementResult.Succeeded(remaining, decrementedShardId);
    }

    /// <summary>
    /// Hoàn stock về đúng shard đã bị trừ.
    ///
    /// <para>
    /// <c>knownShardId</c> nên luôn được truyền — nó là <c>Order.StockShardId</c>, giá trị
    /// THẬT mà <see cref="DecrementStockAsync"/> trả về lúc trừ. Suy lại từ
    /// <c>hash(userId)</c> chỉ đúng khi decrement không fallback; nếu đã fallback sang
    /// shard khác, suy lại sẽ cộng nhầm vào shard hash — một shard phình lên, shard bị
    /// trừ hụt vĩnh viễn, tổng stock không còn khớp hàng thật.
    /// </para>
    ///
    /// <para>
    /// <c>null</c> chỉ chấp nhận cho order tạo trước khi trường này tồn tại (migration cũ,
    /// không có <c>StockShardId</c>) — những order đó chắc chắn được trừ theo hash vì
    /// fallback chưa tồn tại lúc đó, nên suy lại từ hash là đúng cho riêng trường hợp này.
    /// </para>
    /// </summary>
    public async Task RollbackStockAsync(Guid campaignId, Guid userId, int shardCount, int? knownShardId = null)
    {
        var db = _redis.GetDatabase();
        int shardId = knownShardId ?? Math.Abs(userId.GetHashCode()) % shardCount;
        string shardKey = GetShardKey(campaignId, shardId);
        string statusKey = $"campaign:{campaignId}:status";

        // Atomic: INCR stock + reset SOLD_OUT in one Lua call — no race condition
        int soldOutCleared = (int)await db.ScriptEvaluateAsync(
            _rollbackScript,
            [shardKey, statusKey],
            flags: CommandFlags.DemandMaster);

        if (soldOutCleared == 1)
        {
            _logger.LogWarning(
                "Stock rolled back and SOLD_OUT cleared — Campaign {CampaignId}, User {UserId}, Shard {ShardId}",
                campaignId, userId, shardId);
        }
        else
        {
            _logger.LogWarning(
                "Stock rolled back — Campaign {CampaignId}, User {UserId}, Shard {ShardId}",
                campaignId, userId, shardId);
        }
    }

    public async Task<long> GetTotalStockAsync(Guid campaignId, int shardCount)
    {
        var db = _redis.GetDatabase();

        // Parallel reads — không sequential N round-trips
        var tasks = new Task<RedisValue>[shardCount];
        for (int i = 0; i < shardCount; i++)
        {
            tasks[i] = db.StringGetAsync(GetShardKey(campaignId, i));
        }

        var values = await Task.WhenAll(tasks);

        long total = 0;
        foreach (var value in values)
        {
            if (value.HasValue && long.TryParse(value, out long shardStock))
            {
                total += shardStock;
            }
        }

        return total;
    }

    public async Task SetCampaignStatusAsync(
        Guid campaignId, CampaignStatus status, CancellationToken cancellationToken = default)
    {
        var db = _redis.GetDatabase();

        string cacheValue = ToCacheValue(status);
        await db.StringSetAsync(StatusKey(campaignId), cacheValue);

        _logger.LogInformation(
            "Campaign {CampaignId} status cache set to {Status}", campaignId, cacheValue);
    }

    /// <summary>
    /// Enum → dạng chuỗi mà cache đang dùng: UPPER_SNAKE_CASE.
    /// <para>
    /// KHÔNG dùng <c>status.ToString()</c>: nó cho "SoldOut", còn
    /// <c>CampaignStatusMiddleware</c> so sánh với "SOLD_OUT" và <c>check_sold_out.lua</c>
    /// ghi "SOLD_OUT". Lệch hoa/thường ở đây làm middleware ngừng nhận ra campaign đã
    /// hết hàng — một lỗi im lặng, vì không có gì fail, chỉ là guard thôi không chặn nữa.
    /// </para>
    /// </summary>
    private static string ToCacheValue(CampaignStatus status) => status switch
    {
        CampaignStatus.SoldOut => "SOLD_OUT",
        _ => status.ToString().ToUpperInvariant()
    };

    private async Task CheckAndSetSoldOutAsync(IDatabase db, Guid campaignId, int shardCount)
    {
        // Atomic: check all shards + set SOLD_OUT in one Lua call — no stale reads between shards
        var keys = new RedisKey[shardCount + 1];
        for (int i = 0; i < shardCount; i++)
        {
            keys[i] = GetShardKey(campaignId, i);
        }
        keys[shardCount] = $"campaign:{campaignId}:status";

        int result = (int)await db.ScriptEvaluateAsync(
            _checkSoldOutScript,
            keys,
            flags: CommandFlags.DemandMaster);

        if (result == 1)
        {
            _logger.LogInformation("Campaign {CampaignId} is now SOLD_OUT", campaignId);
        }
    }

    private static string GetShardKey(Guid campaignId, int shardId) => $"stock:{campaignId}:shard:{shardId}";

    private static string StatusKey(Guid campaignId) => $"campaign:{campaignId}:status";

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
