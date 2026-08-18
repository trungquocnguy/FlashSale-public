namespace FlashSale.Application.Interfaces;

/// <summary>
/// Whitelist pre-sale registration, lưu ở Redis set <c>whitelist:{campaignId}</c>.
///
/// <para>
/// Whitelist chọn PRIORITY, không phải quyền vào cửa (PRD:550/:675, design.md Decision 1).
/// User không có trong whitelist VẪN được enqueue, chỉ ở normal priority — không 403,
/// không reject ở bất kỳ đâu.
/// </para>
/// </summary>
public interface IWhitelistService
{
    /// <summary>
    /// Ghi user vào whitelist của campaign (SADD — idempotent theo bản chất của set).
    /// </summary>
    Task AddAsync(Guid campaignId, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Kiểm tra membership bằng MỘT lệnh SISMEMBER — không đọc DB trên hot path.
    ///
    /// <para>
    /// KHÔNG bao giờ throw: Redis lỗi → trả <c>false</c> + log warning. Fail xuống normal
    /// priority là degradation chấp nhận được (user vẫn mua được, chỉ mất lợi thế thứ tự);
    /// throw vào request path sẽ biến sự cố Redis thành 500 cho toàn bộ traffic.
    /// </para>
    /// </summary>
    Task<bool> IsWhitelistedAsync(Guid campaignId, Guid userId, CancellationToken cancellationToken = default);
}
