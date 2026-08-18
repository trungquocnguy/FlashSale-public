using FlashSale.Domain.Enums;

namespace FlashSale.Application.DTOs;

/// <summary>
/// Result của 1 payment charge attempt.
/// Success=true → gatewayRef chứa transaction id (lưu vào payment_log).
/// Success=false → errorMessage giải thích lý do (dùng cho log + user notif).
/// </summary>
public sealed record PaymentResult(
    bool Success,
    PaymentAttemptStatus Status,
    string? GatewayRef,
    string? ErrorMessage,
    string? RawResponse = null)
{
    public static PaymentResult Successful(string gatewayRef, string? rawResponse = null)
        => new(true, PaymentAttemptStatus.Success, gatewayRef, null, rawResponse);

    public static PaymentResult Failed(string errorMessage, string? rawResponse = null)
        => new(false, PaymentAttemptStatus.Failed, null, errorMessage, rawResponse);

    public static PaymentResult TimedOut(string errorMessage)
        => new(false, PaymentAttemptStatus.Timeout, null, errorMessage, null);
}
