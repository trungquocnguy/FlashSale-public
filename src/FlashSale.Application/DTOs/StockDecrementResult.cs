namespace FlashSale.Application.DTOs;

/// <summary>
/// <c>ShardId</c> là shard THẬT bị trừ — có thể khác shard suy từ <c>hash(userId)</c> khi
/// cross-shard fallback (PRD DD-1) đã thử shard khác vì shard hash rỗng. Caller phải lưu
/// giá trị này (<see cref="Domain.Entities.Order.StockShardId"/>) để rollback trỏ đúng shard,
/// không phải tính lại từ hash.
/// </summary>
public sealed record StockDecrementResult(bool Success,
    int RemainingStock,
    int? ShardId = null)
{
    public static StockDecrementResult Failed() => new(false, 0);

    public static StockDecrementResult Succeeded(int remaining, int shardId) =>
        new(true, remaining, shardId);
}
