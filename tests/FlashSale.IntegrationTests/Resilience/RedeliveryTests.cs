using FlashSale.Application.Messages;
using FlashSale.Infrastructure.Messaging;
using MassTransit;

namespace FlashSale.IntegrationTests.Resilience;

/// <summary>
/// Lấp gap của bullet "broker redelivery không tạo order trùng" (audit 2026-08-11):
/// <see cref="DeliveryResilienceTests"/> chứng minh retry→DLQ và jittered backoff, nhưng
/// KHÔNG có test nào publish-lại-cùng-message rồi assert không có order trùng. File này lấp chỗ đó.
///
/// <para>
/// Shape test mô phỏng chính xác redelivery sau crash: CÙNG một message (cùng payload, cùng
/// CorrelationId — broker redeliver không serialize lại envelope) được publish HAI LẦN vào queue
/// <c>order-processing</c> production. Bus của fixture (consumer production thật, RabbitMQ thật)
/// xử lý cả hai. Assert: đúng 1 order trong DB, và toàn vẹn stock — Redis còn đúng 9 trên 10,
/// tức stock chỉ bị trừ MỘT LẦN qua cả hai lần delivery.
/// </para>
/// </summary>
[Collection("Integration")]
public class RedeliveryTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    public async Task InitializeAsync()
    {
        await fixture.FlushRedisAsync();
        await fixture.CleanDatabaseAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task SameMessageTwice_RealBroker_CreatesExactlyOneOrder_StockConserved()
    {
        // Arrange — campaign 10 stock, stock init sẵn trên Redis shards
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 10);
        var userId = Guid.NewGuid();
        var message = new ProcessOrderMessage(Guid.NewGuid(), campaign.Id, userId, DateTimeOffset.UtcNow);

        // Act — publish CÙNG message 2 lần qua bus của fixture.
        // KHÔNG dùng GetSendEndpoint("queue:order-processing"): nó tạo send-endpoint RIÊNG
        // và MassTransit sẽ re-declare queue với args mặc định (không có x-max-priority),
        // xung đột với queue đã declare sẵn → 406 PRECONDITION_FAILED.
        // Dùng IBus.Publish: MassTransit route theo topology đã declare sẵn (priority queue).
        var bus = fixture.Services.GetRequiredService<IBus>();
        await bus.Publish(message);
        await bus.Publish(message);

        // Assert 1 — delivery đầu tạo order (Reserved); chờ worker xử lý xong cả hai.
        int created = await fixture.WaitForOrderCountAsync(
            campaign.Id, expectedCount: 1, timeout: TimeSpan.FromSeconds(15));
        created.Should().Be(1, "redelivery must not create a second order for the same user+campaign");

        // Assert 2 — cửa sổ thêm cho "order thứ hai đến muộn" nếu hàng rào dedup có lỗ thủng.
        await Task.Delay(TimeSpan.FromSeconds(2));
        using var scope = fixture.CreateTestScope();
        var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
        var finalCount = await db.Orders.CountAsync(o => o.CampaignId == campaign.Id);
        finalCount.Should().Be(1, "no second order should appear after the redelivery is processed");

        // Assert 3 — toàn vẹn stock: tổng Redis phải đúng 9 (10 ban đầu − 1 order duy nhất).
        // Nếu delivery thứ hai trừ tiếp stock, tổng sẽ là 8 — đó là failure mode mà bullet CV cam kết chặn.
        var stockService = scope.ServiceProvider.GetRequiredService<IStockService>();
        long remaining = await stockService.GetTotalStockAsync(campaign.Id, campaign.ShardCount);
        remaining.Should().Be(9, "stock must be decremented exactly once across both deliveries");
    }
}
