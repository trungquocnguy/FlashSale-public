using System.Diagnostics;

namespace FlashSale.IntegrationTests.Payment;

/// <summary>
/// Test flakiness: Circuit breaker test phụ thuộc timing. 
/// Nếu flaky trên CI, cân nhắc tăng `MinimumThroughput` config để deterministic hơn, 
/// hoặc inject fake time provider vào Polly pipeline (Polly v8 hỗ trợ `TimeProvider`).
/// </summary>
/// <param name="fixture">Integration test fixture</param>
[Collection("Integration")]
public class CircuitBreakerTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => Task.WhenAll(fixture.FlushRedisAsync(), fixture.CleanDatabaseAsync());
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task CircuitBreaker_Opens_After_Threshold_Failures()
    {
        // Arrange — seed enough orders để burn through retries + trigger breaker
        const int orderCount = 8;
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: orderCount);

        // Lưu (userId, orderId), KHÔNG lưu HttpClient: WithAuth() mutate
        // DefaultRequestHeaders của CÙNG một instance fixture.TestClient rồi trả lại chính
        // nó, nên giữ 8 "client" trong list thực chất là giữ 8 tham chiếu tới một object —
        // sau vòng lặp tất cả đều mang JWT của user cuối, và 7 request đầu nhận 403 vì
        // /pay thấy order thuộc user khác. Re-auth ngay trước mỗi request mới đúng.
        var orders = new List<(Guid userId, Guid orderId)>();

        for (int i = 0; i < orderCount; i++)
        {
            var userId = Guid.NewGuid();
            var client = fixture.TestClient.WithAuth(userId);
            await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });
            await fixture.WaitForOrderAsync(campaign.Id, userId, TimeSpan.FromSeconds(5));

            using var scope = fixture.CreateTestScope();
            var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
            var order = await db.Orders.AsNoTracking().FirstAsync(o => o.UserId == userId);
            orders.Add((userId, order.Id));
        }

        // Không dùng successRate: 0.0 — mock gateway map cả Failed VÀ TimedOut thành 402
        // (giống PaymentService thật), và ShouldHandle chỉ tính exception + 5xx là failure.
        // 402 không mở circuit được, đúng thiết kế: thẻ bị từ chối không phải lỗi hạ tầng.
        //
        // Để circuit thật sự mở, gateway phải delay lâu hơn PaymentService:TimeoutSeconds
        // (1s dưới Testing, xem appsettings.Testing.json) — khi đó Polly tự sinh
        // TimeoutRejectedException TRƯỚC khi gateway kịp trả lời, và đó mới là failure
        // ShouldHandle bắt được.
        fixture.ConfigureMockGateway(successRate: 0.0, minDelayMs: 1500, maxDelayMs: 1500);

        // Act
        var responseTimes = new List<long>();
        var statuses = new List<HttpStatusCode>();
        foreach (var (userId, orderId) in orders)
        {
            var client = fixture.TestClient.WithAuth(userId);
            var sw = Stopwatch.StartNew();
            var res = await client.PostAsJsonAsync($"/api/orders/{orderId}/pay", new { });
            sw.Stop();
            responseTimes.Add(sw.ElapsedMilliseconds);
            statuses.Add(res.StatusCode);
        }

        // Guard: mọi request phải thật sự tới được tầng gateway. Nếu một guard sớm trong
        // /pay (order expired, sai status, không phải chủ order) chặn trước, test sẽ đo
        // thời gian của một đường không liên quan tới circuit breaker và cho kết quả vô nghĩa.
        statuses.Should().OnlyContain(
            s => s == HttpStatusCode.GatewayTimeout || s == HttpStatusCode.PaymentRequired,
            "504 (timeout thật) hoặc 402; 400/404/403 nghĩa là request bị chặn trước khi gọi gateway");

        // Assert — circuit đã mở: request sau KHÔNG còn chờ gateway timeout nữa.
        //
        // KHÔNG assert "lastFewAvg < firstFewAvg / 2" như bản trước: thời gian một request
        // /pay bị SAGA compensation chi phối (rollback stock + DB write + SSE publish), không
        // bị gateway chi phối. Khi circuit mở, PaymentEndpoints bắt BrokenCircuitException
        // (dòng 130) và vẫn chạy trọn SAGA, nên response vẫn mất hàng trăm ms. Phép chia đôi
        // đo lẫn cả SAGA nên không nói được gì về circuit.
        //
        // Thứ đo được và đúng nghĩa: request đầu phải chờ ít nhất một lần gateway timeout
        // (>= 1s), còn request cuối phải nhanh hơn HẲN một timeout — tức là Polly đã chặn
        // trước khi gọi gateway.
        double firstFewAvg = responseTimes.Take(3).Average();
        double lastFewAvg = responseTimes.TakeLast(3).Average();

        firstFewAvg.Should().BeGreaterThan(1000,
            "request đầu phải thật sự chờ gateway timeout (TimeoutSeconds = 1s)");

        lastFewAvg.Should().BeLessThan(1000,
            "sau khi circuit mở, Polly chặn trước khi gọi gateway nên không còn tốn 1s timeout");
    }

    [Fact]
    public async Task CircuitBreaker_Recovers_After_Break_Duration()
    {
        // Burn circuit open
        await TriggerCircuitOpenAsync();

        // Wait break duration (30s + buffer)
        await Task.Delay(TimeSpan.FromSeconds(35));

        // Flip gateway về success — PHẢI reset cả delay, không chỉ successRate. Delay
        // 1500ms còn lại từ TriggerCircuitOpenAsync vẫn vượt TimeoutSeconds (1s) và sẽ làm
        // request sau recover tiếp tục timeout dù gateway đã "thành công".
        fixture.ConfigureMockGateway(successRate: 1.0, minDelayMs: 10, maxDelayMs: 30);

        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 1);
        var userId = Guid.NewGuid();
        var client = fixture.TestClient.WithAuth(userId);

        await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });
        await fixture.WaitForOrderAsync(campaign.Id, userId, TimeSpan.FromSeconds(5));

        using var scope = fixture.CreateTestScope();
        var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
        var order = await db.Orders.FirstAsync(o => o.UserId == userId);

        var res = await client.PostAsJsonAsync($"/api/orders/{order.Id}/pay", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK);
    }


    private async Task TriggerCircuitOpenAsync()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 10);

        // Gateway delay > PaymentService:TimeoutSeconds (1s dưới Testing) → Polly sinh
        // TimeoutRejectedException, thứ ShouldHandle tính là failure. successRate: 0.0 một
        // mình KHÔNG mở được circuit vì nó chỉ tạo 402 (business failure). Xem chú thích ở
        // CircuitBreaker_Opens_After_Threshold_Failures.
        fixture.ConfigureMockGateway(successRate: 0.0, minDelayMs: 1500, maxDelayMs: 1500);

        for (int i = 0; i < 8; i++)
        {
            var userId = Guid.NewGuid();
            var client = fixture.TestClient.WithAuth(userId);
            await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });
            await fixture.WaitForOrderAsync(campaign.Id, userId, TimeSpan.FromSeconds(5));

            using var scope = fixture.CreateTestScope();
            var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
            var order = await db.Orders.AsNoTracking().FirstAsync(o => o.UserId == userId);
            await client.PostAsJsonAsync($"/api/orders/{order.Id}/pay", new { });
        }
    }
}