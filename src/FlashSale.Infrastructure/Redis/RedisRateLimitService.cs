using FlashSale.Application.DTOs;
using FlashSale.Application.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace FlashSale.Infrastructure.Redis;

/// <summary>
/// Rate limiter chính, Redis sliding-window (<c>rate_limit_sliding.lua</c>). Ba tier —
/// per-user/campaign, per-IP, global/campaign — đều atomic qua một EVAL, ngưỡng đọc từ
/// <c>IConfiguration</c> (PRD:252).
///
/// <para>
/// Redis lỗi ở BẤT KỲ tier nào → toàn bộ request đó đổ sang <see cref="InMemoryRateLimiter"/>
/// (PRD DD-6, fail closed). Không chỉ bắt <see cref="RedisConnectionException"/>: timeout
/// (<see cref="RedisTimeoutException"/>) hay lỗi kịch bản khác cũng phải degrade, vì hậu quả
/// của việc KHÔNG degrade (throw thẳng ra request) tệ hơn hậu quả của việc degrade nhầm.
/// </para>
/// </summary>
public class RedisRateLimitService : IRateLimiter
{
    private readonly IConnectionMultiplexer _redis;
    private readonly ILogger<RedisRateLimitService> _logger;
    private readonly InMemoryRateLimiter _fallback;
    private readonly string _script;

    private readonly int _userMaxRequests;
    private readonly int _userWindowMs;
    private readonly int _ipMaxRequests;
    private readonly int _ipWindowMs;
    private readonly int _globalMaxRequests;
    private readonly int _globalWindowMs;

    public RedisRateLimitService(
        IConnectionMultiplexer redis,
        IConfiguration configuration,
        ILogger<RedisRateLimitService> logger,
        InMemoryRateLimiter fallback)
    {
        _redis = redis;
        _logger = logger;
        _fallback = fallback;

        _userMaxRequests = ReadInt(configuration, "RateLimit:User:MaxRequests", 3);
        _userWindowMs = ReadInt(configuration, "RateLimit:User:WindowMs", 10_000);
        _ipMaxRequests = ReadInt(configuration, "RateLimit:Ip:MaxRequests", 20);
        _ipWindowMs = ReadInt(configuration, "RateLimit:Ip:WindowMs", 1_000);
        // Global mặc định rất cao — mục đích là chặn tải tổng bất thường, không phải
        // siết user hợp lệ (PRD:252 "global (configurable)").
        _globalMaxRequests = ReadInt(configuration, "RateLimit:Global:MaxRequests", 10_000);
        _globalWindowMs = ReadInt(configuration, "RateLimit:Global:WindowMs", 1_000);

        _script = LoadScript("Redis/Scripts/rate_limit_sliding.lua");
    }

    public Task<RateLimitResult> CheckUserLimitAsync(
        Guid userId, Guid campaignId, CancellationToken cancellationToken = default)
        => CheckAsync(
            $"rl:user:{userId}:{campaignId}",
            _userWindowMs,
            _userMaxRequests,
            $"user {userId} campaign {campaignId}",
            () => _fallback.CheckUserLimitAsync(userId, campaignId, cancellationToken));

    public Task<RateLimitResult> CheckIpLimitAsync(
        string ipAddress, CancellationToken cancellationToken = default)
        => CheckAsync(
            $"rl:ip:{ipAddress}",
            _ipWindowMs,
            _ipMaxRequests,
            $"ip {ipAddress}",
            () => _fallback.CheckIpLimitAsync(ipAddress, cancellationToken));

    public Task<RateLimitResult> CheckGlobalLimitAsync(
        Guid campaignId, CancellationToken cancellationToken = default)
        => CheckAsync(
            $"rl:global:{campaignId}",
            _globalWindowMs,
            _globalMaxRequests,
            $"campaign {campaignId} (global)",
            () => _fallback.CheckGlobalLimitAsync(campaignId, cancellationToken));

    private async Task<RateLimitResult> CheckAsync(
        string key,
        int windowMs,
        int maxRequests,
        string subject,
        Func<Task<RateLimitResult>> fallback)
    {
        try
        {
            var db = _redis.GetDatabase();
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // Member phải duy nhất TRONG key, kể cả khi hai request trùng score (now) —
            // Guid tránh ZADD ghi đè lẫn nhau, khác với math.random trong manual gốc (không
            // deterministic, nhưng ở đây member chỉ cần unique, không cần reproducible).
            string member = $"{now}:{Guid.NewGuid():N}";

            var raw = await db.ScriptEvaluateAsync(
                _script,
                [(RedisKey)key],
                [now, windowMs, maxRequests, member],
                flags: CommandFlags.DemandMaster);

            var parts = (RedisResult[]?)raw;
            if (parts is null || parts.Length < 3)
            {
                _logger.LogWarning(
                    "Unexpected reply shape from rate_limit_sliding for {Subject} — degrading to fallback",
                    subject);
                return await fallback();
            }

            int allowed = (int)parts[0];
            int remaining = (int)parts[1];
            long retryAfterMs = (long)parts[2];

            if (allowed == 1)
            {
                return RateLimitResult.Allow(remaining);
            }

            _logger.LogInformation(
                "Rate limit exceeded — {Subject}, retry after {RetryAfterMs}ms",
                subject, retryAfterMs);

            return RateLimitResult.Deny(
                TimeSpan.FromMilliseconds(retryAfterMs),
                $"Rate limit exceeded for {subject}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Redis down/timeout/protocol lỗi — fail closed sang fallback thấp hơn (PRD DD-6),
            // KHÔNG để lỗi Redis nổi thành 500 hoặc âm thầm cho qua (fail open).
            _logger.LogWarning(
                ex, "Redis rate limit check failed for {Subject} — degrading to in-memory fallback", subject);
            return await fallback();
        }
    }

    private static int ReadInt(IConfiguration configuration, string key, int defaultValue)
        => int.TryParse(configuration[key], out int parsed) && parsed > 0 ? parsed : defaultValue;

    private static string LoadScript(string relativePath)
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
