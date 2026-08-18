namespace FlashSale.Application.Interfaces;

public interface IIdempotencyService
{
    Task<bool> TryAcquireLockAsync(Guid campaignId, Guid userId, TimeSpan ttl);
    Task ReleaseLockAsync(Guid campaignId, Guid userId);

    /// <summary>
    /// Lưu ticket number của user vào Redis khi enqueue, để duplicate request sau có thể
    /// trả position cho user. TTL theo lock.
    /// </summary>
    Task StoreTicketAsync(Guid campaignId, Guid userId, long ticket, TimeSpan ttl);

    /// <summary>
    /// Lấy ticket number đã lưu, hoặc null nếu key đã hết hạn hoặc chưa lưu.
    /// </summary>
    Task<long?> GetTicketAsync(Guid campaignId, Guid userId);
}
