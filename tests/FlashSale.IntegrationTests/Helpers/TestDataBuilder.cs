using FlashSale.Application.Interfaces;
using FlashSale.Domain.Entities;
using FlashSale.Infrastructure.Persistence;
using FlashSale.IntegrationTests.Fixtures;
using Microsoft.Extensions.DependencyInjection;

namespace FlashSale.IntegrationTests.Helpers;

public static class TestDataBuilder
{
    public static async Task<Campaign> CreateActiveCampaignAsync(
        IntegrationTestFixture fixture,
        int stock = 10,
        int shardCount = 4)
    {
        using var scope = fixture.CreateTestScope();
        var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
        var stockService = scope.ServiceProvider.GetRequiredService<IStockService>();

        var campaign = Campaign.Create(
            name: $"Test Sale {Guid.NewGuid():N}",
            price: 999m,
            initialStock: stock,
            maxPerUser: 1,
            shardCount: shardCount,
            startsAt: DateTimeOffset.UtcNow.AddMinutes(-1),
            endsAt: DateTimeOffset.UtcNow.AddHours(1));
        campaign.Activate();

        db.Campaigns.Add(campaign);
        await db.SaveChangesAsync();

        await stockService.InitializeStockAsync(campaign.Id, stock, shardCount);

        return campaign;
    }
}
