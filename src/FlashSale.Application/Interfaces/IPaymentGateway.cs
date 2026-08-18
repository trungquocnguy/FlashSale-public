using FlashSale.Application.DTOs;

namespace FlashSale.Application.Interfaces;

/// <summary>
/// Abstraction for payment gateway. Phase 2 dùng MockPaymentGateway;
/// production swap bằng Stripe/Braintree/etc. Method idempotent theo idempotencyKey.
/// </summary>
public interface IPaymentGateway
{
    Task<PaymentResult> ChargeAsync(PaymentRequest request, CancellationToken cancellationToken = default);
}
