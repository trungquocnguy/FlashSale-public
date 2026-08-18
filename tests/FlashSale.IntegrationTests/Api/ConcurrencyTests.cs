using System.Net;
using System.Net.Http.Json;
using FlashSale.Application.Interfaces;
using FlashSale.Domain.Entities;
using FlashSale.Infrastructure.Persistence;
using FlashSale.IntegrationTests.Fixtures;
using FlashSale.IntegrationTests.Helpers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FlashSale.IntegrationTests.Api;

[Collection("Integration")]
public class ConcurrencyTests(IntegrationTestFixture fixture) : IAsyncLifetime
{

    public async Task InitializeAsync()
    {
        await fixture.FlushRedisAsync();
        await fixture.CleanDatabaseAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task FiftyConcurrentEnqueues_WithTenStock_WorkerCreatesExactlyTenOrders()
    {
        // Arrange
        var campaignId = Guid.NewGuid();
        int stock = 10;
        int shardCount = 4;
        int concurrentRequests = 50;

        using (var scope = fixture.CreateTestScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
            var campaign = Campaign.Create(
                "Concurrency Test Sale",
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

        // Act — fire 50 enqueue requests concurrently
        var tasks = new List<Task<HttpResponseMessage>>();
        for (int i = 0; i < concurrentRequests; i++)
        {
            var userId = Guid.NewGuid();
            var client = fixture.CreateClient();
            client.WithAuth(userId);
            tasks.Add(client.PostAsJsonAsync(
                $"/api/campaigns/{campaignId}/queue",
                new { }));
        }

        var responses = await Task.WhenAll(tasks);

        // Tất cả enqueue response phải là 200 OK (hoặc 200 "duplicate" nếu same user)
        responses.Should().AllSatisfy(r =>
            r.StatusCode.Should().Be(HttpStatusCode.OK));

        // Assert — chờ Worker xử lý tất cả messages, DB phải có đúng 10 orders
        int actualCount = await fixture.WaitForOrderCountAsync(
            campaignId,
            expectedCount: stock,
            timeout: TimeSpan.FromSeconds(15));

        actualCount.Should().Be(stock, $"Expected exactly {stock} orders after Worker processes all messages");

        // Verify Redis stock = 0
        using (var scope = fixture.CreateTestScope())
        {
            var stockService = scope.ServiceProvider.GetRequiredService<IStockService>();
            long totalStock = await stockService.GetTotalStockAsync(campaignId, shardCount);
            totalStock.Should().Be(0, "Total stock should be 0 after selling out");
        }
    }

    [Fact]
    public async Task TenDuplicateEnqueues_SameUser_CreatesExactlyOneOrder()
    {
        // Arrange
        var campaignId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        int stock = 10;
        int shardCount = 4;

        using (var scope = fixture.CreateTestScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
            var campaign = Campaign.Create(
                "Idempotency Test",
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

        // Act — 10 requests cùng userId (idempotency middleware phải chặn trùng lặp)
        var tasks = new List<Task<HttpResponseMessage>>();
        for (int i = 0; i < 10; i++)
        {
            var client = fixture.CreateClient();
            client.WithAuth(userId);
            tasks.Add(client.PostAsJsonAsync($"/api/campaigns/{campaignId}/queue", new { }));
        }

        await Task.WhenAll(tasks);

        // Chờ Worker xử lý
        await fixture.WaitForOrderAsync(campaignId, userId, TimeSpan.FromSeconds(10));

        // DB: chỉ có 1 order cho user này
        using (var scope = fixture.CreateTestScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
            int orderCount = await db.Orders
                .CountAsync(o => o.UserId == userId && o.CampaignId == campaignId);
            orderCount.Should().Be(1, "Only 1 order should be created for same user");
        }
    }
}
