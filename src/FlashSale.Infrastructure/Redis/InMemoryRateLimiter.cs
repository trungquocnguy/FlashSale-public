using System.Collections.Concurrent;
using FlashSale.Application.DTOs;
using FlashSale.Application.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace FlashSale.Infrastructure.Redis;

/// <summary>
/// Fallback khẩn cấp khi Redis không dùng được. Ngưỡng THẤP hơn bản Redis —
/// 1 req / 30s per user (PRD DD-6): fail CLOSED, không fail open.
///
/// <para>
/// Mọi kết quả trả về đều mang cờ <c>Degraded</c>, vì limiter này chỉ được gọi khi
/// Redis đã lỗi. Middleware dựa vào cờ đó để trả <c>503</c> thay vì <c>429</c> —
/// client cần phân biệt "bạn gửi quá nhanh" với "hệ thống đang suy giảm".
/// </para>
///
/// <para>
/// In-memory nên mỗi instance có counter riêng: user hit nhiều pod vẫn lách được.
/// PRD DD-6 chấp nhận đánh đổi này một cách tường minh (fallback phân tán ngoài scope
/// Phase 2) — đây là hạn chế đã biết, không phải defect.
/// </para>
/// </summary>
public class InMemoryRateLimiter : IRateLimiter
{
    // Chặn dictionary phình vô hạn sau một flash sale. Chỉ sweep khi vượt ngưỡng.
    private const int MaxTrackedKeys = 10_000;

    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastSeen = new();
    private readonly ILogger<InMemoryRateLimiter> _logger;
    private readonly TimeSpan _userWindow;
    private readonly TimeSpan _ipWindow;

    // 0 = rảnh, 1 = đang sweep. Nhiều thread cùng sweep chỉ tốn CPU vô ích.
    private int _sweeping;

    public InMemoryRateLimiter(IConfiguration configuration, ILogger<InMemoryRateLimiter> logger)
    {
        _logger = logger;

        _userWindow = TimeSpan.FromSeconds(
            int.TryParse(configuration["RateLimit:Fallback:UserWindowSeconds"], out int userWindow) && userWindow > 0
                ? userWindow
                : 30);

        _ipWindow = TimeSpan.FromSeconds(
            int.TryParse(configuration["RateLimit:Fallback:IpWindowSeconds"], out int ipWindow) && ipWindow > 0
                ? ipWindow
                : 1);
    }

    public Task<RateLimitResult> CheckUserLimitAsync(
        Guid userId, Guid campaignId, CancellationToken cancellationToken = default)
        => Task.FromResult(Check($"user:{userId}:{campaignId}", _userWindow, "user"));

    public Task<RateLimitResult> CheckIpLimitAsync(
        string ipAddress, CancellationToken cancellationToken = default)
        => Task.FromResult(Check($"ip:{ipAddress}", _ipWindow, "ip"));

    /// <summary>
    /// Tier global KHÔNG bị siết ở chế độ fallback — luôn allow (degraded).
    /// <para>
    /// Đây là chủ đích, không phải thiếu sót. Một cửa sổ global 1 req/30s per campaign sẽ
    /// chặn gần như toàn bộ traffic hợp lệ, tức là tự DoS chính mình — đúng cái mà PRD DD-6
    /// gạt bỏ khi chọn "fail closed + in-memory fallback" thay vì "fail closed hoàn toàn".
    /// Kiểm soát fail-closed thực sự nằm ở cửa sổ per-user phía trên.
    /// </para>
    /// </summary>
    public Task<RateLimitResult> CheckGlobalLimitAsync(
        Guid campaignId, CancellationToken cancellationToken = default)
        => Task.FromResult(RateLimitResult.DegradedAllow(0));

    private RateLimitResult Check(string key, TimeSpan window, string tier)
    {
        var now = DateTimeOffset.UtcNow;

        // CAS loop. TryGetValue rồi gán _lastSeen[key] = now (như bản trong manual) KHÔNG
        // atomic: hai request đồng thời cùng thấy "chưa có entry" và cùng được cho qua —
        // limiter 1 req/window lại admit 2, đúng chỗ mà fail-closed phải chắc nhất.
        // TryAdd và TryUpdate đều là CAS, nên chỉ một thread thắng được slot.
        while (true)
        {
            if (_lastSeen.TryAdd(key, now))
            {
                SweepIfCrowded(now);
                return RateLimitResult.DegradedAllow(0);
            }

            if (!_lastSeen.TryGetValue(key, out var last))
            {
                // Bị sweep xoá giữa hai bước — thử lại, vòng sau TryAdd sẽ thắng.
                continue;
            }

            var elapsed = now - last;
            if (elapsed < window)
            {
                // elapsed có thể âm khi thread khác đọc UtcNow nhích sớm hơn; kẹp trần
                // để Retry-After không dài hơn chính window.
                var retryAfter = window - elapsed;
                if (retryAfter > window)
                {
                    retryAfter = window;
                }

                _logger.LogWarning(
                    "Fallback rate limit hit ({Tier}) — retry in {RetrySeconds}s",
                    tier, Math.Round(retryAfter.TotalSeconds, 1));

                return RateLimitResult.DegradedDeny(
                    retryAfter,
                    $"Degraded rate limit ({window.TotalSeconds:0}s window) — Redis unavailable");
            }

            if (_lastSeen.TryUpdate(key, now, last))
            {
                return RateLimitResult.DegradedAllow(0);
            }

            // Mất CAS → request khác vừa chiếm slot. Vòng sau sẽ đọc giá trị mới và deny.
        }
    }

    private void SweepIfCrowded(DateTimeOffset now)
    {
        if (_lastSeen.Count <= MaxTrackedKeys)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _sweeping, 1, 0) != 0)
        {
            return;
        }

        try
        {
            // Cutoff PHẢI lùi ít nhất bằng window dài nhất: xoá một entry còn trong window
            // là mở cửa cho request đáng lẽ bị deny — fail open ngay trong bộ fail-closed.
            var cutoff = now - (_userWindow > _ipWindow ? _userWindow : _ipWindow);

            int removed = 0;
            foreach (var entry in _lastSeen)
            {
                // Overload KeyValuePair chỉ xoá khi value chưa đổi — tránh xoá entry
                // vừa được refresh bởi request khác.
                if (entry.Value < cutoff && _lastSeen.TryRemove(entry))
                {
                    removed++;
                }
            }

            _logger.LogInformation(
                "Fallback rate limiter swept {Removed} stale keys, {Remaining} remaining",
                removed, _lastSeen.Count);
        }
        finally
        {
            Interlocked.Exchange(ref _sweeping, 0);
        }
    }
}
