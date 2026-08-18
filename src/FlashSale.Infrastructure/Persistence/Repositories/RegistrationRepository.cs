using FlashSale.Application.Interfaces;
using FlashSale.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace FlashSale.Infrastructure.Persistence.Repositories;

public class RegistrationRepository(FlashSaleDbContext context) : IRegistrationRepository
{
    public async Task AddAsync(Registration registration, CancellationToken cancellationToken = default)
    {
        context.Registrations.Add(registration);
        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> ExistsAsync(
        Guid userId,
        Guid campaignId,
        CancellationToken cancellationToken = default)
    {
        return await context.Registrations
            .AsNoTracking()
            .AnyAsync(r => r.UserId == userId && r.CampaignId == campaignId, cancellationToken);
    }
}
