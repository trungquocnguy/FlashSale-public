namespace FlashSale.IntegrationTests.Payment;

[Collection("Integration")]
public class PaymentFlowTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => Task.WhenAll(fixture.FlushRedisAsync(), fixture.CleanDatabaseAsync());
    public Task DisposeAsync() => Task.CompletedTask;

    // TODO: Payment_Success_Order_Confirmed
    [Fact]
    public async Task Payment_Success_Order_Confirmed()
    {
        // Arrange — create campaign + activate + enqueue + wait for order
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 5);
        var userId = Guid.NewGuid();

        var client = fixture.TestClient.WithAuth(userId);
        var enqueueRes = await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });
        enqueueRes.StatusCode.Should().Be(HttpStatusCode.OK);

        await fixture.WaitForOrderAsync(campaign.Id, userId, TimeSpan.FromSeconds(5));

        using var scope = fixture.CreateTestScope();
        var db = scope.ServiceProvider.GetRequiredService<Infrastructure.Persistence.FlashSaleDbContext>();
        var order = await db.Orders.FirstAsync(o => o.UserId == userId);

        // Act — pay (MockPaymentGateway configured để 100% success trong test)
        fixture.ConfigureMockGateway(successRate: 1.0);
        var payRes = await client.PostAsJsonAsync($"/api/orders/{order.Id}/pay", new { });

        // Assert
        payRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var refreshed = await db.Orders.AsNoTracking().FirstAsync(o => o.Id == order.Id);
        refreshed.Status.Should().Be(OrderStatus.Confirmed);
        refreshed.ConfirmedAt.Should().NotBeNull();

        var transitions = await db.OrderTransitions
            .AsNoTracking()
            .Where(t => t.OrderId == order.Id)
            .OrderBy(t => t.CreatedAt)
            .ToListAsync();
        transitions.Should().HaveCount(3);
        transitions[0].ToStatus.Should().Be(OrderStatus.Reserved);
        transitions[1].FromStatus.Should().Be(OrderStatus.Reserved);
        transitions[1].ToStatus.Should().Be(OrderStatus.Paying);
        transitions[2].FromStatus.Should().Be(OrderStatus.Paying);
        transitions[2].ToStatus.Should().Be(OrderStatus.Confirmed);

        var paymentLogs = await db.PaymentLogs.AsNoTracking().Where(p => p.OrderId == order.Id).ToListAsync();
        paymentLogs.Should().HaveCount(1);
        paymentLogs[0].Status.Should().Be(PaymentAttemptStatus.Success);
    }

    // TODO: Pay_When_Order_Not_Owned_Returns_403
    [Fact]
    public async Task Pay_When_Order_Not_Owned_Returns_403()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 5);
        var ownerId = Guid.NewGuid();
        var attackerId = Guid.NewGuid();

        var ownerClient = fixture.TestClient.WithAuth(ownerId);
        await ownerClient.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });
        await fixture.WaitForOrderAsync(campaign.Id, ownerId, TimeSpan.FromSeconds(5));

        using var scope = fixture.CreateTestScope();
        var db = scope.ServiceProvider.GetRequiredService<Infrastructure.Persistence.FlashSaleDbContext>();
        var order = await db.Orders.FirstAsync(o => o.UserId == ownerId);

        var attackerClient = fixture.TestClient.WithAuth(attackerId);
        var res = await attackerClient.PostAsJsonAsync($"/api/orders/{order.Id}/pay", new { });

        res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    // TODO: Pay_When_Already_Confirmed_Returns_200_Idempotent
    [Fact]
    public async Task Pay_When_Already_Confirmed_Returns_200_Idempotent()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 5);
        var userId = Guid.NewGuid();
        var client = fixture.TestClient.WithAuth(userId);

        await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });
        await fixture.WaitForOrderAsync(campaign.Id, userId, TimeSpan.FromSeconds(5));

        using var scope = fixture.CreateTestScope();
        var db = scope.ServiceProvider.GetRequiredService<Infrastructure.Persistence.FlashSaleDbContext>();
        var order = await db.Orders.FirstAsync(o => o.UserId == userId);

        fixture.ConfigureMockGateway(successRate: 1.0);

        var res1 = await client.PostAsJsonAsync($"/api/orders/{order.Id}/pay", new { });
        var res2 = await client.PostAsJsonAsync($"/api/orders/{order.Id}/pay", new { });

        res1.StatusCode.Should().Be(HttpStatusCode.OK);
        res2.StatusCode.Should().Be(HttpStatusCode.OK);

        var paymentLogs = await db.PaymentLogs.AsNoTracking().Where(p => p.OrderId == order.Id).ToListAsync();
        paymentLogs.Should().HaveCount(1, "second call should short-circuit when order already Confirmed");
    }
}
