namespace FlashSale.Application.DTOs;

/// <summary>
/// Tên các event SSE. Giá trị dùng làm <c>@event</c> trong payload anonymous object mà
/// mọi publisher thật (<c>PaymentProcessingService</c>, <c>OrderExpiryConsumer</c>,
/// <c>OrderProcessingService</c>, <c>WaitlistService</c>) đang emit — xem <c>SseEnvelope</c>
/// (task 7.3) cho shape khung ngoài <c>{timestamp, payload}</c>.
/// </summary>
public static class SseEventTypes
{
    public const string YourTurn = "your_turn";
    public const string Position = "position";
    public const string OrderExpired = "order_expired";
    public const string PaymentConfirmed = "payment_confirmed";
    public const string PaymentFailed = "payment_failed";
    public const string SoldOut = "sold_out";
    public const string WaitlistOffer = "waitlist_offer";
    public const string Heartbeat = "heartbeat";
    public const string Connected = "connected";
}