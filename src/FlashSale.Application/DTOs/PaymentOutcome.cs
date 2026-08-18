namespace FlashSale.Application.DTOs;

public sealed record PaymentOutcome(bool Success, string Message, bool IsCompensated)
{
    public static PaymentOutcome Succeeded(string message) => new(true, message, IsCompensated: false);
    public static PaymentOutcome Compensated(string reason) => new(false, reason, IsCompensated: true);
    public static PaymentOutcome Rejected(string reason) => new(false, reason, IsCompensated: false);
}