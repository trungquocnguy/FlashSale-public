using FlashSale.Application.DTOs;

namespace FlashSale.Application.Interfaces;

/// <summary>
/// Sliding-window rate limiter. Ba tier độc lập: per-user (per campaign), per-IP, và global
/// (per campaign, PRD:252 — "global (configurable)"). Implementation Redis-backed là chính;
/// fallback in-memory dùng threshold THẤP hơn (fail closed, PRD DD-6) — xem task 5.3.
/// </summary>
public interface IRateLimiter
{
    /// <summary>
    /// Tier per-user, tính riêng theo từng campaign (key <c>rl:user:{userId}:{campaignId}</c>).
    /// </summary>
    Task<RateLimitResult> CheckUserLimitAsync(
        Guid userId,
        Guid campaignId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Tier per-IP (key <c>rl:ip:{ip}</c>). Caller phải tự bỏ qua tier này khi
    /// không xác định được IP — <c>RemoteIpAddress</c> null là bình thường dưới
    /// <c>WebApplicationFactory</c>.
    /// </summary>
    Task<RateLimitResult> CheckIpLimitAsync(
        string ipAddress,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Tier global — tổng request tới một campaign, bất kể user/IP nào (key
    /// <c>rl:global:{campaignId}</c>). Ngưỡng/window đọc từ <c>IConfiguration</c>
    /// (<c>RateLimit:Global:MaxRequests</c> / <c>RateLimit:Global:WindowMs</c>),
    /// mặc định rất cao vì mục đích là chặn tổng tải bất thường, không phải chặn user
    /// hợp lệ (PRD:252).
    /// </summary>
    Task<RateLimitResult> CheckGlobalLimitAsync(
        Guid campaignId,
        CancellationToken cancellationToken = default);
}
