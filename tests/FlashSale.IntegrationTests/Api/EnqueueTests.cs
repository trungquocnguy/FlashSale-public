
using System.Net;
using System.Net.Http.Json;
using FlashSale.Application.DTOs;
using FlashSale.Domain.Entities;
using FlashSale.Infrastructure.Persistence;
using FlashSale.IntegrationTests.Fixtures;
using FlashSale.IntegrationTests.Helpers;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace FlashSale.IntegrationTests.Api;

[Collection("Integration")]
// Share fixture instance across all tests in this collection
public class EnqueueTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    public Task DisposeAsync() => Task.CompletedTask;
    public async Task InitializeAsync()
    {
        await fixture.FlushRedisAsync();
        await fixture.CleanDatabaseAsync();
    }

    [Fact]
    public async Task PostQueue_ReturnsQueuedWithCorrelationId()
    {
        // Arrange
        var campaignId = await SeedActiveCampaignAsync(stock: 10, shardCount: 4);
        var userId = Guid.NewGuid();

        var client = fixture.CreateClient();
        client.WithAuth(userId);

        // Act
        var response = await client.PostAsJsonAsync(
            $"/api/campaigns/{campaignId}/queue",
            new { });

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<QueueResponse>();
        body.Should().NotBeNull();
        body.Status.Should().Be("queued");
        body.CorrelationId.Should().NotBeNull().And.NotBe(Guid.Empty);
    }

    [Fact]
    public async Task PostQueue_ThenWorkerProcesses_OrderCreatedInDb()
    {
        // Arrange
        var campaignId = await SeedActiveCampaignAsync(stock: 10, shardCount: 4);
        var userId = Guid.NewGuid();

        var client = fixture.CreateClient();
        client.WithAuth(userId);

        // Act — publish message
        var response = await client.PostAsJsonAsync(
            $"/api/campaigns/{campaignId}/queue",
            new { });
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // Assert — poll DB, expect order created within timeout
        bool orderCreated = await fixture.WaitForOrderAsync(
            campaignId, userId, TimeSpan.FromSeconds(10));

        orderCreated.Should().BeTrue("Worker should have processed the message and created order");
    }

    private async Task<Guid> SeedActiveCampaignAsync(int stock, int shardCount)
    {
        var campaignId = Guid.NewGuid();

        using (var scope = fixture.CreateTestScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
            var campaign = Campaign.Create(
                "Enqueue Test Campaign",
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
            var stockService = scope.ServiceProvider
                .GetRequiredService<Application.Interfaces.IStockService>();
            await stockService.InitializeStockAsync(campaignId, stock, shardCount);
        }

        return campaignId;
    }
}