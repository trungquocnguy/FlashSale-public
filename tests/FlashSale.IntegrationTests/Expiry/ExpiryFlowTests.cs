using System.Net.Http.Json;
using FlashSale.Application.Interfaces;
using FlashSale.Application.Messages;
using FlashSale.Domain.Enums;
using FlashSale.Infrastructure.Persistence;
using FlashSale.IntegrationTests.Fixtures;
using FlashSale.IntegrationTests.Helpers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FlashSale.IntegrationTests.Expiry;

[Collection("Integration")]
public class ExpiryFlowTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => Task.WhenAll(fixture.FlushRedisAsync(), fixture.CleanDatabaseAsync());
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Expiry_Reserved_Without_Payment_Cancels_And_Releases_Stock()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 3);
        var userId = Guid.NewGuid();

        var client = fixture.TestClient.WithAuth(userId);
        await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });
        await fixture.WaitForOrderAsync(campaign.Id, userId, TimeSpan.FromSeconds(5));

        using var scope = fixture.CreateTestScope();
        var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
        var order = await db.Orders.FirstAsync(o => o.UserId == userId);

        var stockService = scope.ServiceProvider.GetRequiredService<IStockService>();
        long stockBefore = await stockService.GetTotalStockAsync(campaign.Id, campaign.ShardCount);

        // Act — publish expiry message trực tiếp (không chờ 5 phút)
        var scheduler = scope.ServiceProvider.GetRequiredService<IExpirySchedulerService>();
        await scheduler.ScheduleAsync(new OrderExpiryMessage(
            order.Id, campaign.Id, userId,
            ReEnqueueCount: 0,
            ScheduledFor: DateTimeOffset.UtcNow));

        // Assert — order CANCELLED + stock released
        bool cancelled = await fixture.WaitForOrderStatusAsync(order.Id, OrderStatus.Cancelled, TimeSpan.FromSeconds(10));
        cancelled.Should().BeTrue();

        long stockAfter = await stockService.GetTotalStockAsync(campaign.Id, campaign.ShardCount);
        stockAfter.Should().Be(stockBefore + 1);

        var refreshed = await db.Orders.AsNoTracking().FirstAsync(o => o.Id == order.Id);
        refreshed.CancelReason.Should().Contain("expired");
    }
}
