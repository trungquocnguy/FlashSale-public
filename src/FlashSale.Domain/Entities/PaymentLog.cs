using FlashSale.Domain.Enums;
using FlashSale.Domain.Exceptions;

namespace FlashSale.Domain.Entities;

/// <summary>
/// Audit entry cho mỗi payment attempt. Mỗi order có thể có nhiều PaymentLog
/// (retry: attempt 1 fail → attempt 2). IdempotencyKey = orderId:attemptNumber.
/// </summary>
public class PaymentLog
{
    public Guid Id { get; private set; }
    public Guid OrderId { get; private set; }
    public string IdempotencyKey { get; private set; } = null!;
    public int AttemptNumber { get; private set; }
    public PaymentAttemptStatus Status { get; private set; }
    public decimal Amount { get; private set; }
    public string? GatewayRef { get; private set; }
    public string? GatewayResponse { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    private PaymentLog() { }

    public static PaymentLog Create(
        Guid orderId,
        int attemptNumber,
        PaymentAttemptStatus status,
        decimal amount,
        string? gatewayRef,
        string? gatewayResponse)
    {
        if (orderId == Guid.Empty)
        {
            throw new DomainException("OrderId cannot be empty");
        }
        if (attemptNumber <= 0)
        {
            throw new DomainException("AttemptNumber must be positive");
        }
        if (amount < 0)
        {
            throw new DomainException("Amount cannot be negative");
        }

        return new PaymentLog
        {
            Id = Guid.NewGuid(),
            OrderId = orderId,
            IdempotencyKey = $"{orderId}:{attemptNumber}",
            AttemptNumber = attemptNumber,
            Status = status,
            Amount = amount,
            GatewayRef = gatewayRef,
            GatewayResponse = gatewayResponse,
            CreatedAt = DateTimeOffset.UtcNow
        };
    }
}
