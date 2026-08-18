using FlashSale.Application.DTOs;
using FlashSale.Domain.Enums;

namespace FlashSale.Application.Interfaces;

public interface IStockService
{
    Task<int> InitializeStockAsync(Guid campaignId, int totalStock, int shardCount);
    Task<StockDecrementResult> DecrementStockAsync(Guid campaignId, Guid userId, int shardCount);

    /// <summary>
    /// Hoàn stock về shard đã bị trừ. Luôn truyền <paramref name="knownShardId"/> khi có
    /// (từ <c>Order.StockShardId</c>) — cross-shard fallback (PRD DD-1) có thể đã trừ ở
    /// shard khác shard suy từ hash(userId); null chỉ đúng cho order tạo trước khi trường
    /// này tồn tại. Xem doc-comment implementation để biết vì sao suy lại có thể sai shard.
    /// </summary>
    Task RollbackStockAsync(Guid campaignId, Guid userId, int shardCount, int? knownShardId = null);
    Task<long> GetTotalStockAsync(Guid campaignId, int shardCount);

    /// <summary>
    /// Ghi cache trạng thái campaign vào <c>campaign:{campaignId}:status</c> — key mà
    /// <c>CampaignStatusMiddleware</c> đọc để reject sớm mà không phải chạm DB.
    ///
    /// <para>
    /// Đặt ở đây, KHÔNG tạo service mới: key này hiện do implementation của interface này
    /// ghi ở cả ba đường (<see cref="InitializeStockAsync"/> đặt ACTIVE,
    /// <c>stock_rollback.lua</c> gỡ SOLD_OUT, <c>check_sold_out.lua</c> đặt SOLD_OUT).
    /// Thêm một service thứ hai cùng ghi một key sẽ chia quyền sở hữu key ra hai chỗ.
    /// </para>
    ///
    /// <para>
    /// Cache, KHÔNG phải nguồn sự thật: caller phải commit status vào DB trước
    /// (<c>ICampaignRepository.ApplyTransitionAsync</c>), rồi mới gọi hàm này.
    /// </para>
    /// </summary>
    Task SetCampaignStatusAsync(
        Guid campaignId, CampaignStatus status, CancellationToken cancellationToken = default);
}
