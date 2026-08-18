using System.Text.Json;

namespace FlashSale.IntegrationTests.Operational;

[Collection("Integration")]
public class OperationalHardeningTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => Task.WhenAll(fixture.FlushRedisAsync(), fixture.CleanDatabaseAsync());
    public Task DisposeAsync() => Task.CompletedTask;

    // 11.7(a) — Order status transitions write OrderTransition audit rows
    [Fact]
    public async Task OrderTransitions_AreAudited()
    {
        // Arrange — enqueue → Reserved, then payment → Paying → Confirmed
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 5);
        var userId = Guid.NewGuid();

        var client = fixture.TestClient.WithAuth(userId);
        var enqueueRes = await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });
        enqueueRes.StatusCode.Should().Be(HttpStatusCode.OK);

        await fixture.WaitForOrderAsync(campaign.Id, userId, TimeSpan.FromSeconds(5));

        using var scope = fixture.CreateTestScope();
        var db = scope.ServiceProvider.GetRequiredService<Infrastructure.Persistence.FlashSaleDbContext>();
        var order = await db.Orders.FirstAsync(o => o.UserId == userId);

        // Act — pay (triggers Reserved → Paying → Confirmed)
        fixture.ConfigureMockGateway(successRate: 1.0);
        var payRes = await client.PostAsJsonAsync($"/api/orders/{order.Id}/pay", new { });
        payRes.StatusCode.Should().Be(HttpStatusCode.OK);

        await fixture.WaitForOrderStatusAsync(order.Id, OrderStatus.Confirmed, TimeSpan.FromSeconds(3));

        // Assert — three transitions: Reserved, Paying, Confirmed
        var transitions = await db.OrderTransitions
            .AsNoTracking()
            .Where(t => t.OrderId == order.Id)
            .OrderBy(t => t.CreatedAt)
            .ToListAsync();

        transitions.Should().HaveCount(3);
        transitions[0].ToStatus.Should().Be(OrderStatus.Reserved);
        transitions[0].FromStatus.Should().BeNull();

        transitions[1].FromStatus.Should().Be(OrderStatus.Reserved);
        transitions[1].ToStatus.Should().Be(OrderStatus.Paying);

        transitions[2].FromStatus.Should().Be(OrderStatus.Paying);
        transitions[2].ToStatus.Should().Be(OrderStatus.Confirmed);

        transitions.Should().OnlyContain(t => t.CreatedAt > DateTimeOffset.MinValue);
    }

    // 11.7(b) — Payment window extends exactly once, +2 min, 7 min hard maximum
    [Fact]
    public async Task PaymentWindow_ExtendsOnce_ThenHardMax()
    {
        // Arrange — create order in Paying state
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 5);
        var userId = Guid.NewGuid();

        var client = fixture.TestClient.WithAuth(userId);
        await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });
        await fixture.WaitForOrderAsync(campaign.Id, userId, TimeSpan.FromSeconds(5));

        using var scope = fixture.CreateTestScope();
        var db = scope.ServiceProvider.GetRequiredService<Infrastructure.Persistence.FlashSaleDbContext>();
        var order = await db.Orders.FirstAsync(o => o.UserId == userId);

        // Transition to Paying to enable extension
        fixture.ConfigureMockGateway(successRate: 0.0); // fail to keep it in Paying
        await client.PostAsJsonAsync($"/api/orders/{order.Id}/pay", new { });
        await fixture.WaitForOrderStatusAsync(order.Id, OrderStatus.Paying, TimeSpan.FromSeconds(3));

        order = await db.Orders.AsNoTracking().FirstAsync(o => o.Id == order.Id);
        var originalExpiry = order.ExpiresAt;

        // Act — first extension should succeed (+2 min)
        var extended1 = order.TryExtend();
        extended1.Should().BeTrue();
        order.ExpiresAt.Should().BeCloseTo(originalExpiry.AddMinutes(2), TimeSpan.FromSeconds(1));
        order.Extended.Should().BeTrue();

        // Act — second extension should fail (already extended once)
        var extended2 = order.TryExtend();
        extended2.Should().BeFalse();
        order.Extended.Should().BeTrue(); // still true, but no further extension

        // Assert — total window is 7 min max (5 + 2)
        var totalWindow = order.ExpiresAt - order.CreatedAt;
        totalWindow.Should().BeLessThanOrEqualTo(TimeSpan.FromMinutes(7));
    }

    // 11.7(c) — GET /api/campaigns/{id} works without JWT
    [Fact]
    public async Task GetCampaign_WorksAnonymously()
    {
        // Arrange
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 10);

        // Act — no WithAuth()
        var client = fixture.TestClient;
        var res = await client.GetAsync($"/api/campaigns/{campaign.Id}");

        // Assert
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("id").GetGuid().Should().Be(campaign.Id);
        body.GetProperty("name").GetString().Should().Be(campaign.Name);
        body.GetProperty("status").GetString().Should().Be("Active");
    }

    // 11.13 — payment_logs rows are written with all required fields
    [Fact]
    public async Task PaymentLogs_AreWritten_WithAllFields()
    {
        // Arrange — enqueue + wait for order
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 5);
        var userId = Guid.NewGuid();

        var client = fixture.TestClient.WithAuth(userId);
        await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });
        await fixture.WaitForOrderAsync(campaign.Id, userId, TimeSpan.FromSeconds(5));

        using var scope = fixture.CreateTestScope();
        var db = scope.ServiceProvider.GetRequiredService<Infrastructure.Persistence.FlashSaleDbContext>();
        var order = await db.Orders.FirstAsync(o => o.UserId == userId);

        // Act — pay (success)
        fixture.ConfigureMockGateway(successRate: 1.0);
        await client.PostAsJsonAsync($"/api/orders/{order.Id}/pay", new { });
        await fixture.WaitForOrderStatusAsync(order.Id, OrderStatus.Confirmed, TimeSpan.FromSeconds(3));

        // Assert — payment_logs row exists with all fields
        var logs = await db.PaymentLogs
            .AsNoTracking()
            .Where(p => p.OrderId == order.Id)
            .ToListAsync();

        logs.Should().HaveCount(1);
        var log = logs[0];

        log.IdempotencyKey.Should().Be($"{order.Id}:1"); // orderId:attemptNumber
        log.AttemptNumber.Should().Be(1);
        log.Status.Should().Be(PaymentAttemptStatus.Success);
        log.Amount.Should().Be(campaign.Price);
        log.GatewayRef.Should().NotBeNullOrEmpty();
        log.GatewayResponse.Should().NotBeNullOrEmpty();
        log.CreatedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(5));
    }

    // 11.13 additional — payment failure also logs
    [Fact]
    public async Task PaymentLogs_RecordFailures()
    {
        // Arrange
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 5);
        var userId = Guid.NewGuid();

        var client = fixture.TestClient.WithAuth(userId);
        await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });
        await fixture.WaitForOrderAsync(campaign.Id, userId, TimeSpan.FromSeconds(5));

        using var scope = fixture.CreateTestScope();
        var db = scope.ServiceProvider.GetRequiredService<Infrastructure.Persistence.FlashSaleDbContext>();
        var order = await db.Orders.FirstAsync(o => o.UserId == userId);

        // Act — pay with failure
        fixture.ConfigureMockGateway(successRate: 0.0);
        var res = await client.PostAsJsonAsync($"/api/orders/{order.Id}/pay", new { });

        // Assert — 402 Payment Required (mock gateway failure), and payment_logs has Failed status
        res.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);

        var logs = await db.PaymentLogs
            .AsNoTracking()
            .Where(p => p.OrderId == order.Id)
            .ToListAsync();

        logs.Should().HaveCount(1);
        logs[0].Status.Should().Be(PaymentAttemptStatus.Failed);
        logs[0].IdempotencyKey.Should().Be($"{order.Id}:1");
    }
}
