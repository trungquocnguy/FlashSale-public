namespace FlashSale.Application.DTOs;

/// <summary>
/// Payment charge request. IdempotencyKey = "{orderId}:{attemptNumber}".
/// Retry cùng key → cùng result (không charge 2 lần).
/// </summary>
public sealed record PaymentRequest(
    Guid OrderId,
    decimal Amount,
    string IdempotencyKey,
    int AttemptNumber);
