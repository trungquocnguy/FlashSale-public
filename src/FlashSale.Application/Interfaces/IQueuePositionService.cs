namespace FlashSale.Application.Interfaces;

/// <summary>
/// Số vé đã cấp cho một request, kèm vị trí xấp xỉ trong queue tại thời điểm cấp.
/// </summary>
/// <param name="Ticket">Số vé tăng đơn điệu (INCR queue:seq:{campaignId}).</param>
/// <param name="Position">
/// Vị trí xấp xỉ = Ticket - done. Xấp xỉ vì done có thể nhích lên ngay sau khi đọc,
/// và vì consumer chạy song song nên thứ tự hoàn thành không khớp thứ tự vé.
/// Không hứa chính xác trong API contract.
/// </param>
public sealed record QueueTicket(long Ticket, long Position);

/// <summary>
/// Đếm vé queue bằng hai counter Redis per-campaign — thay cho LLEN queue:{campaignId}
/// (không dùng được: message nằm trong RabbitMQ, không nằm trong Redis list).
///
/// <para>
/// position = userTicket - done, depth = seq - done. Cả hai O(1), không đọc DB,
/// không query broker (RabbitMQ management API quá chậm cho hot path).
/// </para>
///
/// <para>
/// Toàn bộ method là best-effort: KHÔNG bao giờ throw. Counter là telemetry phục vụ
/// UX (position) và load shedding (depth) — Redis lỗi không được phép làm fail một
/// order đã publish/xử lý thành công. Lỗi trả về null và ghi log warning.
/// </para>
/// </summary>
public interface IQueuePositionService
{
    /// <summary>
    /// Cấp số vé kế tiếp cho campaign và trả về vị trí xấp xỉ. Gọi lúc enqueue.
    /// </summary>
    /// <returns>Vé đã cấp, hoặc null khi Redis lỗi (caller vẫn tiếp tục, chỉ mất field position).</returns>
    Task<QueueTicket?> ReserveTicketAsync(Guid campaignId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Đánh dấu một message đã rời queue. PHẢI gọi trên MỌI đường ra của message —
    /// success, sold_out, duplicate, rejected, và cả catch-all failure. Bỏ sót một
    /// đường thì done tụt lại sau seq vĩnh viễn, depth phình vô hạn và
    /// QueueDepthMiddleware bắt đầu reject traffic hợp lệ.
    ///
    /// <para>
    /// Idempotent theo <paramref name="correlationId"/>: MassTransit retry cùng một
    /// delivery, broker redeliver sau khi worker crash — đếm hai lần đẩy done vượt seq
    /// làm depth âm, còn tệ hơn đếm thiếu.
    /// </para>
    /// </summary>
    /// <returns>
    /// done mới sau khi tăng; null khi message này đã được đếm trước đó, hoặc khi Redis lỗi.
    /// </returns>
    Task<long?> MarkDoneAsync(Guid campaignId, Guid correlationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Độ sâu queue xấp xỉ = seq - done. Dùng cho load shedding.
    /// </summary>
    /// <returns>Depth (kẹp sàn 0), hoặc null khi Redis lỗi — caller nên fail-open, đừng shed khi không đo được.</returns>
    Task<long?> GetDepthAsync(Guid campaignId, CancellationToken cancellationToken = default);
}
