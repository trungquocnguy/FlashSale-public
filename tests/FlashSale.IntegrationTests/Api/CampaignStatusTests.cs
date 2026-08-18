using System.Net;
using System.Net.Http.Json;
using FlashSale.Application.Interfaces;
using FlashSale.Domain.Entities;
using FlashSale.Infrastructure.Persistence;
using FlashSale.IntegrationTests.Fixtures;
using FlashSale.IntegrationTests.Helpers;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace FlashSale.IntegrationTests.Api;

[Collection("Integration")]
public class CampaignStatusTests(IntegrationTestFixture fixture) : IAsyncLifetime
{

    public async Task InitializeAsync()
    {
        await fixture.FlushRedisAsync();
        await fixture.CleanDatabaseAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task QueueRequest_WhenCampaignSoldOut_Returns410Gone()
    {
        // Arrange
        var campaignId = Guid.NewGuid();

        // Set SOLD_OUT in Redis directly
        var redisDb = fixture.GetRedisDatabase();
        await redisDb.StringSetAsync($"campaign:{campaignId}:status", "SOLD_OUT");

        // Seed campaign in DB (status Active, nhưng Redis đã SOLD_OUT)
        using (var scope = fixture.CreateTestScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
            var campaign = Campaign.Create(
                "Sold Out Test",
                999m, 100, 1, 4,
                DateTime.UtcNow.AddHours(-1),
                DateTime.UtcNow.AddHours(1));
            typeof(Campaign).GetProperty("Id")!.SetValue(campaign, campaignId);
            campaign.Activate();
            db.Campaigns.Add(campaign);
            await db.SaveChangesAsync();
        }

        // Act
        var client = fixture.CreateClient();
        client.WithAuth(Guid.NewGuid());
        var response = await client.PostAsJsonAsync($"/api/campaigns/{campaignId}/queue", new { });

        // Assert — CampaignStatusMiddleware should intercept
        response.StatusCode.Should().Be(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task StockExhaustion_SetsRedisCampaignStatusToSoldOut()
    {
        var campaignId = Guid.NewGuid();
        int stock = 2;
        int shardCount = 1;

        using (var scope = fixture.CreateTestScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
            var campaign = Campaign.Create(
                "Exhaust Stock Test",
                999m, stock, 1, shardCount,
                DateTime.UtcNow.AddHours(-1),
                DateTime.UtcNow.AddHours(1));
            typeof(Campaign).GetProperty("Id")!.SetValue(campaign, campaignId);
            campaign.Activate();
            db.Campaigns.Add(campaign);
            await db.SaveChangesAsync();
        }

        using (var scope = fixture.CreateTestScope())
        {
            var stockService = scope.ServiceProvider.GetRequiredService<IStockService>();
            await stockService.InitializeStockAsync(campaignId, stock, shardCount);
        }

        // Enqueue purchase requests until stock is exhausted
        for (int i = 0; i < stock; i++)
        {
            var client = fixture.CreateClient();
            client.WithAuth(Guid.NewGuid());
            await client.PostAsJsonAsync($"/api/campaigns/{campaignId}/queue", new { });
        }

        // Chờ Worker consume + update status
        await fixture.WaitForOrderCountAsync(campaignId, stock, TimeSpan.FromSeconds(10));

        // Redis status phải chuyển sang SOLD_OUT
        var redisDb = fixture.GetRedisDatabase();
        var status = await redisDb.StringGetAsync($"campaign:{campaignId}:status");
        status.ToString().Should().Be("SOLD_OUT");

        // Next request bị reject sớm ở middleware
        var nextClient = fixture.CreateClient();
        nextClient.WithAuth(Guid.NewGuid());
        var response = await nextClient.PostAsJsonAsync($"/api/campaigns/{campaignId}/queue", new { });
        response.StatusCode.Should().Be(HttpStatusCode.Gone);
    }
}
