using FlashSale.Application.Interfaces;
using FlashSale.Domain.Entities;
using FlashSale.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace FlashSale.Infrastructure.Persistence.Repositories;

public class CampaignRepository(FlashSaleDbContext context) : ICampaignRepository
{

    public async Task<Campaign?> GetByIdAsync(Guid campaignId)
    {
        return await context.Campaigns
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == campaignId);
    }

    public async Task<List<Campaign>> GetActiveCampaignsAsync(CancellationToken cancellationToken = default)
    {
        return await context.Campaigns
            .AsNoTracking()
            .Where(c => c.Status == CampaignStatus.Active)
            .ToListAsync(cancellationToken);
    }

    public async Task UpdateStatusAsync(Guid campaignId, CampaignStatus newStatus)
    {
        await context.Campaigns
            .Where(c => c.Id == campaignId)
            .ExecuteUpdateAsync(setter => setter
                .SetProperty(c => c.Status, newStatus));
    }

    public async Task ApplyTransitionAsync(
        Guid campaignId,
        CampaignTransition transition,
        CancellationToken cancellationToken = default)
    {
        if (transition.CampaignId != campaignId)
        {
            throw new ArgumentException(
                $"Transition belongs to campaign {transition.CampaignId}, not {campaignId}",
                nameof(transition));
        }

        // Status + audit row phải atomic. ExecuteUpdateAsync gửi SQL ngay (không qua
        // change tracker), nên chỉ có transaction tường minh mới gộp được nó với INSERT.
        await using var tx = await context.Database.BeginTransactionAsync(cancellationToken);

        int rowsAffected = await context.Campaigns
            .Where(c => c.Id == campaignId)
            .ExecuteUpdateAsync(
                setter => setter.SetProperty(c => c.Status, transition.ToStatus),
                cancellationToken);

        if (rowsAffected == 0)
        {
            // Không có campaign → rollback, đừng để lại audit row trỏ vào hư không.
            await tx.RollbackAsync(cancellationToken);
            throw new InvalidOperationException($"Campaign {campaignId} not found");
        }

        context.CampaignTransitions.Add(transition);
        await context.SaveChangesAsync(cancellationToken);

        await tx.CommitAsync(cancellationToken);
    }
}
