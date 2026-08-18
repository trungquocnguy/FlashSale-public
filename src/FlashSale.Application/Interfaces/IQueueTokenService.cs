namespace FlashSale.Application.Interfaces;

/// <summary>
/// Claims đọc ra từ một queue token hợp lệ.
/// </summary>
public sealed record QueueTokenClaims(
    Guid UserId,
    Guid CampaignId,
    DateTimeOffset EnqueuedAt);

/// <summary>
/// Phát/verify short-lived token cho SSE reconnect. Token này KHÔNG phải access token:
/// nó không mang <c>sub</c>/<c>nameidentifier</c>, nên endpoint SSE phải
/// <c>AllowAnonymous()</c> rồi validate trong handler (task 7.3, design Decision 6).
/// </summary>
public interface IQueueTokenService
{
    /// <summary>
    /// Phát token cho một lần enqueue. Lifetime 30 phút (task 7.1).
    /// </summary>
    string Issue(Guid userId, Guid campaignId, DateTimeOffset enqueuedAt);

    /// <summary>
    /// Trả null cho MỌI trường hợp lỗi (sai signature, hết hạn, thiếu claim, rác) —
    /// không throw, vì caller là edge của một request ẩn danh.
    /// </summary>
    QueueTokenClaims? TryValidate(string token);
}
