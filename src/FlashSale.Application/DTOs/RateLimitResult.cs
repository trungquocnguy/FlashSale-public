namespace FlashSale.Application.DTOs;

/// <summary>
/// Kết quả check rate limit của một tier (user / ip / global).
/// <paramref name="RetryAfter"/> phải là phần còn lại THỰC của window hiện tại —
/// nó được map thẳng ra header <c>Retry-After</c> (PRD:279, :658), nên hằng số cứng là sai.
/// </summary>
/// <param name="Allowed">true → request được đi tiếp.</param>
/// <param name="Remaining">Số request còn lại trong window. 0 khi đã chạm limit.</param>
/// <param name="RetryAfter">Thời gian còn lại của window; chỉ có giá trị khi bị deny.</param>
/// <param name="Reason">Tier nào deny — dùng cho log/response, không lộ PII.</param>
/// <param name="Degraded">
/// true → quyết định này đến từ fallback in-memory vì Redis không dùng được (PRD DD-6),
/// KHÔNG phải từ sliding window Redis. Middleware map cờ này ra status code:
/// deny thường → <c>429</c>, deny ở trạng thái degraded → <c>503</c> (PRD:118, :252).
/// Không có cờ này thì caller buộc phải đoán qua chuỗi <paramref name="Reason"/> — vừa mong manh
/// vừa dễ trả sai status code, mà đúng status code chính là nửa còn lại của yêu cầu fail-closed.
/// </param>
public sealed record RateLimitResult(
    bool Allowed,
    int Remaining,
    TimeSpan? RetryAfter,
    string? Reason,
    bool Degraded = false)
{
    public static RateLimitResult Allow(int remaining) => new(true, remaining, null, null);

    public static RateLimitResult Deny(TimeSpan retryAfter, string reason) => new(false, 0, retryAfter, reason);

    /// <summary>Allow phát ra bởi fallback in-memory — request đi tiếp, nhưng caller biết đang ở chế độ degraded.</summary>
    public static RateLimitResult DegradedAllow(int remaining) => new(true, remaining, null, null, Degraded: true);

    /// <summary>Deny phát ra bởi fallback in-memory → phải trả 503 + Retry-After, không phải 429.</summary>
    public static RateLimitResult DegradedDeny(TimeSpan retryAfter, string reason)
        => new(false, 0, retryAfter, reason, Degraded: true);
}
