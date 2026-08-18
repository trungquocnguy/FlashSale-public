using FlashSale.Domain.Entities;

namespace FlashSale.Application.Interfaces;

public interface IPaymentLogRepository
{
    Task AddAsync(PaymentLog log, CancellationToken cancellationToken = default);
    Task<PaymentLog?> GetByIdempotencyKeyAsync(string idempotencyKey);
    Task<IReadOnlyList<PaymentLog>> GetByOrderIdAsync(Guid orderId);
}
