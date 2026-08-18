namespace FlashSale.IntegrationTests.Payment;

[Collection("Integration")]
public class PaymentSagaTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => Task.WhenAll(fixture.FlushRedisAsync(), fixture.CleanDatabaseAsync());
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task PaymentFail_StockReleased_OrderCancelled()
    {
        // Arrange
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 5);
        var userId = Guid.NewGuid();

        var client = fixture.TestClient.WithAuth(userId);
        await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });
        await fixture.WaitForOrderAsync(campaign.Id, userId, TimeSpan.FromSeconds(5));

        using var scope = fixture.CreateTestScope();
        var db = scope.ServiceProvider.GetRequiredService<Infrastructure.Persistence.FlashSaleDbContext>();
        var stockService = scope.ServiceProvider.GetRequiredService<IStockService>();

        var order = await db.Orders.FirstAsync(o => o.UserId == userId);

        // Mock gateway: 100% failure
        fixture.ConfigureMockGateway(successRate: 0.0, timeoutRate: 0.0);

        // Act
        var res = await client.PostAsJsonAsync($"/api/orders/{order.Id}/pay", new { });

        // Assert
        res.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);

        var refreshed = await db.Orders.AsNoTracking().FirstAsync(o => o.Id == order.Id);
        refreshed.Status.Should().Be(OrderStatus.Cancelled);
        refreshed.CancelReason.Should().Contain("SAGA");

        long stockAfter = await stockService.GetTotalStockAsync(campaign.Id, campaign.ShardCount);
        stockAfter.Should().Be(campaign.InitialStock,
            "stock should be fully released after SAGA compensation");

        var paymentLogs = await db.PaymentLogs.AsNoTracking()
            .Where(p => p.OrderId == order.Id).ToListAsync();
        paymentLogs.Should().HaveCount(1);
        paymentLogs[0].Status.Should().Be(PaymentAttemptStatus.Failed);

        var transitions = await db.OrderTransitions.AsNoTracking()
            .Where(t => t.OrderId == order.Id)
            .OrderBy(t => t.CreatedAt)
            .ToListAsync();
        transitions.Should().HaveCount(3); // null→RESERVED, RESERVED→PAYING, PAYING→CANCELLED
        transitions[2].ToStatus.Should().Be(OrderStatus.Cancelled);
    }

    [Fact]
    public async Task PaymentFail_NewUserCanBuyReleasedStock()
    {
        // Arrange — stock 1
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 1);
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();

        var clientA = fixture.TestClient.WithAuth(userA);
        await clientA.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });
        await fixture.WaitForOrderAsync(campaign.Id, userA, TimeSpan.FromSeconds(5));

        using (var scope = fixture.CreateTestScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Infrastructure.Persistence.FlashSaleDbContext>();
            var orderA = await db.Orders.FirstAsync(o => o.UserId == userA);

            fixture.ConfigureMockGateway(successRate: 0.0, timeoutRate: 0.0);
            var payRes = await clientA.PostAsJsonAsync($"/api/orders/{orderA.Id}/pay", new { });
            payRes.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        }

        // User B giờ có thể mua (stock released)
        var clientB = fixture.TestClient.WithAuth(userB);
        var enqueueB = await clientB.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });
        enqueueB.StatusCode.Should().Be(HttpStatusCode.OK);
        await fixture.WaitForOrderAsync(campaign.Id, userB, TimeSpan.FromSeconds(5));

        using (var scope = fixture.CreateTestScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Infrastructure.Persistence.FlashSaleDbContext>();
            var orderB = await db.Orders.FirstAsync(o => o.UserId == userB);

            fixture.ConfigureMockGateway(successRate: 1.0);
            var res = await clientB.PostAsJsonAsync($"/api/orders/{orderB.Id}/pay", new { });
            res.StatusCode.Should().Be(HttpStatusCode.OK);

            var confirmed = await db.Orders.AsNoTracking().CountAsync(o =>
                o.CampaignId == campaign.Id && o.Status == OrderStatus.Confirmed);
            confirmed.Should().Be(1);
        }
    }
}