namespace FlashSale.Application.DTOs;

/// <summary>
/// Response chung của queue flow.
/// </summary>
/// <param name="Status">reserved | sold_out | duplicate | not_found | rejected | error | queued.</param>
/// <param name="OrderId">Chỉ có ở status "reserved".</param>
/// <param name="Message">Mô tả cho client.</param>
/// <param name="CorrelationId">Trace id của lần enqueue.</param>
/// <param name="QueueToken">Token để reconnect SSE (task 7.1/7.2). Chỉ có ở status "queued".</param>
/// <param name="Position">
/// Vị trí XẤP XỈ trong hàng chờ, lấy từ ticket counter (<c>queue:seq</c> − <c>queue:done</c>).
/// KHÔNG chính xác: priority enqueue cho user whitelist chen lên trước, nên vị trí thực của
/// một user thường tụt lại sau số này. Đừng hứa exactness ở tầng API (tasks.md 2.7).
/// </param>
public record QueueResponse(
    string Status,
    Guid? OrderId,
    string Message,
    Guid? CorrelationId = null,
    string? QueueToken = null,
    long? Position = null)
{
    public static QueueResponse Reserved(Guid orderId, string message)
        => new("reserved", orderId, message);

    public static QueueResponse SoldOut(string message)
        => new("sold_out", null, message);

    public static QueueResponse Duplicate(string message)
        => new("duplicate", null, message);

    public static QueueResponse NotFound(string message)
        => new("not_found", null, message);

    public static QueueResponse Rejected(string message)
        => new("rejected", null, message);

    public static QueueResponse Error(string message)
        => new("error", null, message);

    public static QueueResponse Queued(
        Guid correlationId,
        string? queueToken = null,
        long? position = null)
        => new("queued", null, "Request queued for processing", correlationId, queueToken, position);
}
