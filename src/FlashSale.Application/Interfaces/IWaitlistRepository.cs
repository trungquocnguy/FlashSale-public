using FlashSale.Domain.Entities;

namespace FlashSale.Application.Interfaces;

/// <summary>
/// Waitlist persistence. Đọc/ghi bảng <c>waitlist</c>.
/// </summary>
public interface IWaitlistRepository
{
    Task AddAsync(Waitlist entry, CancellationToken cancellationToken = default);

    /// <summary>
    /// Claim entry FIFO kế tiếp còn được offer: <c>status='WAITING' AND round_count &lt; 3</c>,
    /// <c>ORDER BY registered_at ASC LIMIT 1 FOR UPDATE SKIP LOCKED</c> (HLD Diagram 9:1016).
    /// SKIP LOCKED là bắt buộc — nhiều worker chạy song song không được claim trùng entry.
    /// Trả null khi không còn entry nào eligible.
    /// </summary>
    Task<Waitlist?> TryClaimNextAsync(Guid campaignId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Persist thay đổi state của entry (sau <c>MarkNotified()</c> / <c>ResetToWaiting()</c>).
    /// </summary>
    Task UpdateAsync(Waitlist entry, CancellationToken cancellationToken = default);

    /// <summary>
    /// Số entry còn <c>WAITING</c> — điều kiện "drained" của transition sang ENDED (task 6.3).
    /// </summary>
    Task<int> CountWaitingAsync(Guid campaignId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Vị trí 1-based của user trong hàng chờ, tính theo <c>registered_at</c>.
    /// Trả 0 khi user không có entry <c>WAITING</c>.
    /// </summary>
    Task<int> GetPositionAsync(Guid userId, Guid campaignId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Đã opt-in chưa — phục vụ idempotency của <c>POST /waitlist</c> (task 6.4).
    /// </summary>
    Task<bool> ExistsAsync(Guid userId, Guid campaignId, CancellationToken cancellationToken = default);
}
