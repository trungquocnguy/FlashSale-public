using FlashSale.Application.DTOs;
using FlashSale.Application.Messages;
using FlashSale.Domain.Entities;

namespace FlashSale.IntegrationTests.Api;

/// <summary>
/// Task 3.5 + 3.8: register → queue end-to-end trên broker thật.
///
/// <para>
/// Hai câu hỏi cần chứng minh, không được suy đoán:
/// 1. Priority set lúc publish có sống sót qua chặng fanout exchange → priority queue?
///    (nếu KHÔNG thì phải đổi sang <c>Send</c> tới endpoint cụ thể thay vì <c>Publish</c>)
/// 2. User chưa đăng ký có vẫn được enqueue ở normal priority, KHÔNG bị 403?
///    (design.md Decision 1: whitelist chọn priority, không phải quyền vào cửa)
/// </para>
/// </summary>
[Collection("Integration")]
public class RegistrationPriorityTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    public Task DisposeAsync() => Task.CompletedTask;

    public async Task InitializeAsync()
    {
        await fixture.FlushRedisAsync();
        await fixture.CleanDatabaseAsync();
    }

    [Fact]
    public async Task PostRegister_OnUnknownCampaign_Returns404()
    {
        var client = fixture.CreateClient();
        client.WithAuth(Guid.NewGuid());

        var response = await client.PostAsJsonAsync(
            $"/api/campaigns/{Guid.NewGuid()}/register", new { });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PostRegister_WithoutJwt_Returns401()
    {
        var campaignId = await SeedActiveCampaignAsync();

        // Không gắn Authorization header
        var client = fixture.CreateClient();

        var response = await client.PostAsJsonAsync(
            $"/api/campaigns/{campaignId}/register", new { });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task PostRegister_Twice_IsIdempotent_AndInsertsExactlyOneRow()
    {
        var campaignId = await SeedActiveCampaignAsync();
        var userId = Guid.NewGuid();

        var client = fixture.CreateClient();
        client.WithAuth(userId);

        var first = await client.PostAsJsonAsync($"/api/campaigns/{campaignId}/register", new { });
        var second = await client.PostAsJsonAsync($"/api/campaigns/{campaignId}/register", new { });

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        second.StatusCode.Should().Be(HttpStatusCode.OK, "register phải idempotent (task 3.8)");

        // UNIQUE(user_id, campaign_id) chỉ chặn ở tầng DB — assert row count để chắc rằng
        // endpoint không dựa vào exception để đạt idempotency trong happy path.
        using var scope = fixture.CreateTestScope();
        var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
        int rows = await db.Registrations
            .CountAsync(r => r.UserId == userId && r.CampaignId == campaignId);
        rows.Should().Be(1);

        // Và whitelist Redis phải có user (đây là thứ quyết định priority ở bước queue).
        bool whitelisted = await fixture.GetRedisDatabase()
            .SetContainsAsync($"whitelist:{campaignId}", userId.ToString());
        whitelisted.Should().BeTrue();
    }

    [Fact]
    public async Task RegisteredUser_QueueMessage_CarriesHighPriority_ThroughFanoutHop()
    {
        // ĐÂY là verify step của task 3.5: priority phải nằm trên AMQP message property
        // sau khi đi qua fanout exchange, không chỉ trong payload JSON.
        var campaignId = await SeedActiveCampaignAsync();
        var userId = Guid.NewGuid();

        using var probe = new AmqpPriorityProbe(fixture.CreateRawAmqpConnection());

        var client = fixture.CreateClient();
        client.WithAuth(userId);

        var register = await client.PostAsJsonAsync($"/api/campaigns/{campaignId}/register", new { });
        register.StatusCode.Should().Be(HttpStatusCode.OK);

        var queue = await client.PostAsJsonAsync($"/api/campaigns/{campaignId}/queue", new { });
        queue.StatusCode.Should().Be(HttpStatusCode.OK);

        var observed = await probe.WaitForMessageAsync(TimeSpan.FromSeconds(10));

        observed.Should().NotBeNull("probe queue bind vào fanout exchange nên phải nhận được bản copy");
        observed!.Value.Body.Should().Contain(userId.ToString());

        // Nếu assertion này fail: priority KHÔNG sống sót qua fanout hop →
        // phải chuyển luồng whitelist/waitlist sang Send tới endpoint cụ thể thay vì Publish.
        observed.Value.Priority.Should().Be(
            MessagePriority.High,
            "priority phải đi cùng message qua exchange dưới dạng AMQP property");
    }

    [Fact]
    public async Task NonRegisteredUser_StillGetsQueued200_AtNormalPriority_NotForbidden()
    {
        // design.md Decision 1 (locked): KHÔNG có 403 ở bất kỳ đâu.
        var campaignId = await SeedActiveCampaignAsync();
        var userId = Guid.NewGuid();

        using var probe = new AmqpPriorityProbe(fixture.CreateRawAmqpConnection());

        var client = fixture.CreateClient();
        client.WithAuth(userId);

        // Cố tình KHÔNG gọi /register
        var queue = await client.PostAsJsonAsync($"/api/campaigns/{campaignId}/queue", new { });

        queue.StatusCode.Should().Be(
            HttpStatusCode.OK, "user chưa đăng ký vẫn phải được enqueue, không 403");

        var body = await queue.Content.ReadFromJsonAsync<QueueResponse>();
        body.Should().NotBeNull();
        body!.Status.Should().Be("queued");

        var observed = await probe.WaitForMessageAsync(TimeSpan.FromSeconds(10));
        observed.Should().NotBeNull();

        // Publisher bỏ qua TrySetPriority khi priority = 0 → property không được set.
        // Cả "không set" và "set = 0" đều đúng nghĩa normal; chấp nhận cả hai, miễn KHÔNG phải High.
        (observed!.Value.Priority ?? MessagePriority.Normal)
            .Should().Be(MessagePriority.Normal);
    }

    [Fact]
    public void OrderProcessingQueue_HasMaxPriorityArgument()
    {
        // Queue argument của RabbitMQ là bất biến: nếu hook EnablePriority không chạy,
        // queue sinh ra thiếu x-max-priority và broker sẽ bỏ qua priority của mọi message.
        // Đọc thẳng từ broker qua passive declare thay vì tin vào config.
        using var connection = fixture.CreateRawAmqpConnection();
        using var channel = connection.CreateModel();

        // QueueDeclarePassive: chỉ kiểm tra tồn tại, không tạo/sửa gì.
        var declared = channel.QueueDeclarePassive(
            FlashSale.Infrastructure.Messaging.MassTransitExtensions.OrderProcessingQueueName);

        declared.QueueName.Should().Be("order-processing");

        // Passive declare không trả arguments — xác nhận bằng cách declare lại ĐÚNG argument.
        // Nếu queue hiện tại không có x-max-priority = 5, broker trả PRECONDITION_FAILED (406).
        using var verifyChannel = connection.CreateModel();
        var act = () => verifyChannel.QueueDeclare(
            queue: FlashSale.Infrastructure.Messaging.MassTransitExtensions.OrderProcessingQueueName,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: new Dictionary<string, object>
            {
                ["x-max-priority"] = (int)MessagePriority.MaxPriority
            });

        act.Should().NotThrow(
            "queue order-processing phải đã có x-max-priority = 5 (task 3.5/3.6)");
    }

    private async Task<Guid> SeedActiveCampaignAsync(int stock = 10, int shardCount = 4)
    {
        var campaignId = Guid.NewGuid();

        using (var scope = fixture.CreateTestScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
            var campaign = Campaign.Create(
                "Registration Priority Test Campaign",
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

        return campaignId;
    }
}
