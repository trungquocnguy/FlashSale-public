using FlashSale.Application.Interfaces;
using FlashSale.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace FlashSale.Infrastructure.Persistence.Repositories;

public class PaymentLogRepository(FlashSaleDbContext context) : IPaymentLogRepository
{
    public async Task AddAsync(PaymentLog log, CancellationToken cancellationToken = default)
    {
        context.PaymentLogs.Add(log);
        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task<PaymentLog?> GetByIdempotencyKeyAsync(string idempotencyKey) {
        return await context.PaymentLogs
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.IdempotencyKey == idempotencyKey);
    }
    
    public async Task<IReadOnlyList<PaymentLog>> GetByOrderIdAsync(Guid orderId) {
        return await context.PaymentLogs
            .AsNoTracking()
            .Where(p => p.OrderId == orderId)
            .OrderBy(p => p.CreatedAt)
            .ToListAsync();
    }
}
