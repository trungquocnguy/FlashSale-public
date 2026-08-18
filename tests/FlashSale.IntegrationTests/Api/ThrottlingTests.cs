using System.Text.Json;
using FlashSale.Api.Middleware;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using StackExchange.Redis;

namespace FlashSale.IntegrationTests.Api;

/// <summary>
/// Task 5.8 — verify rate limit + queue-depth shedding thật, không suy luận.
///
/// <para>
/// Cả hai middleware TẮT mặc định dưới environment <c>Testing</c> (task 5.7), nên mỗi test ở
/// đây tự dựng một host riêng và bật đúng cờ nó cần qua <see cref="WebApplicationFactory{T}.WithWebHostBuilder"/>.
/// Cách đó dùng LẠI ba container của <see cref="IntegrationTestFixture"/> (delegate của
/// <c>ConfigureWebHost</c> gốc vẫn chạy trước), nên không có Postgres/Redis/RabbitMQ nào bị
/// khởi động thêm — đồng thời chứng minh luôn rằng cờ config bật lại được, tức là thiết kế
/// của task 5.7 không khoá vĩnh viễn tính năng khỏi tầm kiểm chứng.
/// </para>
///
/// <para>
/// Mỗi test bật ĐÚNG một trong hai middleware. Bật cả hai thì một 503 không phân biệt được là
/// của depth guard hay của fallback rate limiter, và test sẽ xanh vì lý do sai.
/// </para>
/// </summary>
[Collection("Integration")]
public class ThrottlingTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    private readonly List<WebApplicationFactory<Program>> _factories = [];

    public async Task InitializeAsync()
    {
        await fixture.FlushRedisAsync();
        await fixture.CleanDatabaseAsync();
    }

    public async Task DisposeAsync()
    {
        foreach (var factory in _factories)
        {
            await factory.DisposeAsync();
        }
    }

    // ─── Rate limit: tier per-user ────────────────────────────────────────────

    [Fact]
    public async Task FourthUserRequestWithinWindow_Returns429_WithRetryAfter()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 100, shardCount: 1);

        // Chỉ bật rate limit. Depth guard tắt để một 503 của nó không bị đọc nhầm thành 429.
        var client = CreateThrottledClient(new Dictionary<string, string?>
        {
            [ThrottlingOptions.RateLimitEnabledKey] = "true"
        });

        var userId = Guid.NewGuid();
        client.WithAuth(userId);

        // Ngưỡng PRD:252 = 3 req / 10s per user per campaign.
        var statuses = new List<HttpStatusCode>();
        HttpResponseMessage? fourth = null;
        for (int i = 0; i < 4; i++)
        {
            var response = await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });
            statuses.Add(response.StatusCode);
            fourth = response;
        }

        // 3 request đầu qua được. Request 2 và 3 trả 200 "duplicate" (IdempotencyMiddleware,
        // chạy SAU rate limit) — vẫn là 200, và vẫn tiêu một slot rate limit, đó là điều cần.
        statuses.Take(3).Should().AllSatisfy(
            s => s.Should().Be(HttpStatusCode.OK),
            "3 request đầu trong window 10s phải được cho qua");

        fourth!.StatusCode.Should().Be(
            HttpStatusCode.TooManyRequests,
            "request thứ 4 trong 10s vượt ngưỡng per-user → 429 (PRD:252)");

        int retryAfter = ReadRetryAfterSeconds(fourth);
        retryAfter.Should().BeInRange(
            1, 10, "Retry-After phải là phần còn lại thực của window 10s, không phải hằng số (task 11.5)");

        var body = await ReadJsonAsync(fourth);
        body.GetProperty("status").GetString().Should().Be(
            "rate_limited", "429 phải đến từ sliding window Redis, không phải fallback degraded");
    }

    [Fact]
    public async Task UserLimit_IsScopedPerCampaign()
    {
        var campaignA = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 100, shardCount: 1);
        var campaignB = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 100, shardCount: 1);

        var client = CreateThrottledClient(new Dictionary<string, string?>
        {
            [ThrottlingOptions.RateLimitEnabledKey] = "true"
        });

        var userId = Guid.NewGuid();
        client.WithAuth(userId);

        // Dùng hết quota của campaign A
        for (int i = 0; i < 3; i++)
        {
            await client.PostAsJsonAsync($"/api/campaigns/{campaignA.Id}/queue", new { });
        }

        var blockedOnA = await client.PostAsJsonAsync($"/api/campaigns/{campaignA.Id}/queue", new { });
        blockedOnA.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

        // Campaign B có counter riêng — key là rl:user:{userId}:{campaignId}, per-campaign
        // (HLD:859 + PRD, KHÔNG phải rl:{userId}:10s của HLD:213).
        var allowedOnB = await client.PostAsJsonAsync($"/api/campaigns/{campaignB.Id}/queue", new { });
        allowedOnB.StatusCode.Should().Be(
            HttpStatusCode.OK, "quota của campaign A không được ảnh hưởng tới campaign B");
    }

    // ─── Rate limit: tier per-IP ──────────────────────────────────────────────

    [Fact]
    public async Task RequestsOverIpLimit_FromOneIp_Return429()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 500, shardCount: 1);

        // WindowMs nới lên 10s (giữ nguyên MaxRequests = 20) để test deterministic: với window
        // 1s thật thì kết quả phụ thuộc vào việc 21 request HTTP có kịp nằm trong 1 giây hay
        // không — flaky, và flaky ở đây tệ hơn là kém giống production. Ngưỡng 20 req/1s mặc
        // định đã được verify riêng ở tầng Lua trên Redis thật (25 request cùng một
        // millisecond → 20 allowed / 5 denied); test này verify phần còn lại: middleware
        // ĐANG áp tier per-IP và map nó ra 429 + Retry-After.
        var client = CreateThrottledClient(new Dictionary<string, string?>
        {
            [ThrottlingOptions.RateLimitEnabledKey] = "true",
            ["RateLimit:Ip:MaxRequests"] = "20",
            ["RateLimit:Ip:WindowMs"] = "10000"
        });

        // RemoteIpAddress là null dưới WebApplicationFactory, nên IP đến từ X-Forwarded-For.
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.7");

        // Mỗi request một user khác nhau → tier per-user (3 req/10s) không thể là thứ deny;
        // nếu dùng cùng một user thì request thứ 4 đã 429 vì lý do khác và test vô nghĩa.
        var statuses = new List<HttpStatusCode>();
        HttpResponseMessage? last = null;
        for (int i = 0; i < 21; i++)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post, $"/api/campaigns/{campaign.Id}/queue")
            {
                Content = JsonContent.Create(new { })
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", JwtHelper.GenerateToken(Guid.NewGuid()));

            last?.Dispose();
            last = await client.SendAsync(request);
            statuses.Add(last.StatusCode);
        }

        statuses.Take(20).Should().AllSatisfy(
            s => s.Should().Be(HttpStatusCode.OK), "20 request đầu từ IP này còn trong ngưỡng");

        last!.StatusCode.Should().Be(
            HttpStatusCode.TooManyRequests, "request thứ 21 từ cùng một IP vượt ngưỡng per-IP");
        ReadRetryAfterSeconds(last).Should().BeGreaterThan(0);

        last.Dispose();
    }

    [Fact]
    public async Task UnresolvableClientIp_SkipsIpTier_WithoutThrowing()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 500, shardCount: 1);

        // Không set X-Forwarded-For → RemoteIpAddress null dưới WebApplicationFactory →
        // tier per-IP phải bị BỎ QUA (task 5.4), không NRE và cũng không âm thầm cho qua
        // tier per-user.
        var client = CreateThrottledClient(new Dictionary<string, string?>
        {
            [ThrottlingOptions.RateLimitEnabledKey] = "true",
            ["RateLimit:Ip:MaxRequests"] = "2",
            ["RateLimit:Ip:WindowMs"] = "60000"
        });

        // 5 request, mỗi request một user mới. Nếu tier per-IP không bị bỏ qua thì với
        // MaxRequests = 2 request thứ 3 đã bị chặn.
        for (int i = 0; i < 5; i++)
        {
            var userClient = CreateAnotherClient();
            userClient.WithAuth(Guid.NewGuid());
            var response = await userClient.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });
            response.StatusCode.Should().Be(
                HttpStatusCode.OK,
                "không xác định được IP thì tier per-IP phải được bỏ qua, không phải dồn hết vào một key chung");
        }

        // Tier per-user vẫn còn hiệu lực — đây là nửa còn lại của yêu cầu.
        var repeatClient = CreateAnotherClient();
        repeatClient.WithAuth(Guid.NewGuid());
        var repeatCampaign = campaign.Id;
        for (int i = 0; i < 3; i++)
        {
            await repeatClient.PostAsJsonAsync($"/api/campaigns/{repeatCampaign}/queue", new { });
        }

        var blocked = await repeatClient.PostAsJsonAsync($"/api/campaigns/{repeatCampaign}/queue", new { });
        blocked.StatusCode.Should().Be(
            HttpStatusCode.TooManyRequests,
            "bỏ qua tier per-IP không được phép làm mất tier per-user");
    }

    // ─── Rate limit: fallback fail-closed khi Redis chết ──────────────────────

    [Fact]
    public async Task RedisDown_SecondRequestWithin30s_Returns503_WithRetryAfter()
    {
        // Campaign phải seed TRƯỚC khi dựng host Redis-chết — seed đi qua IStockService của
        // host gốc (Redis thật). Host dưới đây chỉ dùng để phát request.
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 100, shardCount: 1);

        var client = CreateThrottledClient(
            new Dictionary<string, string?>
            {
                [ThrottlingOptions.RateLimitEnabledKey] = "true"
            },
            killRedis: true);

        var userId = Guid.NewGuid();
        client.WithAuth(userId);

        // Request 1: Redis chết → RedisRateLimitService degrade sang InMemoryRateLimiter,
        // cửa sổ fallback 1 req/30s cho phép request đầu. Mọi thành phần Redis khác trên
        // đường đi đều best-effort nên request vẫn phải tới được endpoint → 200.
        var first = await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });
        first.StatusCode.Should().Be(
            HttpStatusCode.OK,
            "request đầu trong 30s phải được cho qua và không có lỗi nào lộ ra client");

        // Request 2 trong cùng 30s: vượt ngưỡng fallback → 503, KHÔNG phải 429.
        // Phân biệt này là yêu cầu: 429 = "bạn gửi quá nhanh", 503 = "hệ thống đang suy giảm"
        // (PRD:118, DD-6).
        var second = await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });
        second.StatusCode.Should().Be(
            HttpStatusCode.ServiceUnavailable,
            "Redis chết + vượt ngưỡng fallback → 503, fail CLOSED (PRD DD-6)");

        int retryAfter = ReadRetryAfterSeconds(second);
        retryAfter.Should().BeInRange(
            1, 30, "Retry-After phải phản ánh phần còn lại của cửa sổ fallback 30s");

        var body = await ReadJsonAsync(second);
        body.GetProperty("status").GetString().Should().Be(
            "degraded_rate_limited",
            "503 này phải được nhận diện là đường degraded, không lẫn với 503 của depth guard");
    }

    // ─── Queue-depth shedding ─────────────────────────────────────────────────

    [Fact]
    public async Task DepthOverNormalThreshold_Returns503_WithRetryAfter()
    {
        // stock còn 5 / initial 10 → KHÔNG low stock (5 >= 10 × 10%) → threshold = 5 × 2 = 10.
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 10, shardCount: 1);
        await SetRemainingStockAsync(campaign.Id, 5);
        await SetQueueDepthAsync(campaign.Id, depth: 11);

        var client = CreateThrottledClient(new Dictionary<string, string?>
        {
            [ThrottlingOptions.QueueDepthEnabledKey] = "true"
        });
        client.WithAuth(Guid.NewGuid());

        var response = await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });

        response.StatusCode.Should().Be(
            HttpStatusCode.ServiceUnavailable, "depth 11 > threshold 10 (stock 5 × 2) → shed");
        ReadRetryAfterSeconds(response).Should().BeGreaterThan(0);

        var body = await ReadJsonAsync(response);
        body.GetProperty("status").GetString().Should().Be("queue_full");
        body.GetProperty("depth").GetInt64().Should().Be(11, "depth phải đọc từ ticket counter seq − done");
        body.GetProperty("threshold").GetInt64().Should().Be(10);
    }

    [Fact]
    public async Task LowStock_TightensThreshold_SoSameDepthIsShed()
    {
        // Hai campaign CÙNG stock còn lại (5) và CÙNG depth (8). Khác duy nhất: InitialStock.
        // Giữ hai biến kia bằng nhau là điều làm test này chứng minh được đúng một thứ —
        // rằng chính việc thắt ngưỡng (×2 → ×1.2) gây ra reject, không phải stock hay depth.
        //
        //   low  : initial 100, remaining 5  → 5 < 10  → threshold = 5 × 1.2 = 6  → 8 > 6  → 503
        //   normal: initial 10, remaining 5  → 5 >= 1  → threshold = 5 × 2   = 10 → 8 <= 10 → 200
        var lowStockCampaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 100, shardCount: 1);
        var normalCampaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 10, shardCount: 1);

        await SetRemainingStockAsync(lowStockCampaign.Id, 5);
        await SetRemainingStockAsync(normalCampaign.Id, 5);
        await SetQueueDepthAsync(lowStockCampaign.Id, depth: 8);
        await SetQueueDepthAsync(normalCampaign.Id, depth: 8);

        var client = CreateThrottledClient(new Dictionary<string, string?>
        {
            [ThrottlingOptions.QueueDepthEnabledKey] = "true"
        });

        var lowStockClient = CreateAnotherClient();
        lowStockClient.WithAuth(Guid.NewGuid());
        var shed = await lowStockClient.PostAsJsonAsync($"/api/campaigns/{lowStockCampaign.Id}/queue", new { });

        var normalClient = CreateAnotherClient();
        normalClient.WithAuth(Guid.NewGuid());
        var admitted = await normalClient.PostAsJsonAsync($"/api/campaigns/{normalCampaign.Id}/queue", new { });

        shed.StatusCode.Should().Be(
            HttpStatusCode.ServiceUnavailable,
            "stock còn < 10% initial → threshold thắt về stock × 1.2 = 6, depth 8 vượt ngưỡng (PRD:548-549)");
        (await ReadJsonAsync(shed)).GetProperty("threshold").GetInt64().Should().Be(6);

        admitted.StatusCode.Should().Be(
            HttpStatusCode.OK,
            "cùng depth 8 và cùng stock 5, nhưng không low-stock → threshold 10 → vẫn được nhận");
    }

    [Fact]
    public async Task DepthUnavailable_FailsOpen_AndAdmits()
    {
        // GetDepthAsync trả null khi Redis lỗi → depth guard fail OPEN (ngược chiều rate
        // limiter, có chủ đích): không đo được depth thì không có cơ sở reject traffic hợp lệ.
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 10, shardCount: 1);

        var client = CreateThrottledClient(
            new Dictionary<string, string?>
            {
                [ThrottlingOptions.QueueDepthEnabledKey] = "true"
            },
            killRedis: true);
        client.WithAuth(Guid.NewGuid());

        var response = await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });

        response.StatusCode.Should().Be(
            HttpStatusCode.OK, "Redis lỗi → không đo được depth → fail open, không shed");
    }

    // ─── Task 5.7: mặc định TẮT dưới Testing ─────────────────────────────────

    [Fact]
    public async Task DefaultTestingEnvironment_DoesNotThrottle()
    {
        // Đây chính là điều kiện mà ConcurrencyTests dựa vào: 50 request đồng thời từ MỘT
        // host, mọi response 200. Assert trực tiếp ở đây để nếu default bị đổi, lỗi hiện ra
        // ngay tại chỗ thay vì làm ConcurrencyTests đỏ vì một lý do trông không liên quan.
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 100, shardCount: 1);

        var client = fixture.CreateClient();
        client.WithAuth(Guid.NewGuid());

        var statuses = new List<HttpStatusCode>();
        for (int i = 0; i < 6; i++)
        {
            var response = await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });
            statuses.Add(response.StatusCode);
        }

        statuses.Should().AllSatisfy(
            s => s.Should().Be(HttpStatusCode.OK),
            "rate limit + depth guard phải TẮT mặc định dưới environment Testing (task 5.7)");
    }

    // ─── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Host mới với throttling bật theo <paramref name="settings"/>, dùng lại container của
    /// fixture. <paramref name="killRedis"/> trỏ <see cref="IConnectionMultiplexer"/> vào một
    /// endpoint chết để mô phỏng Redis down — KHÔNG dừng container Redis dùng chung, vì làm vậy
    /// sẽ phá mọi test khác trong collection.
    /// </summary>
    private HttpClient CreateThrottledClient(Dictionary<string, string?> settings, bool killRedis = false)
    {
        var factory = fixture.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));

            if (killRedis)
            {
                builder.ConfigureServices(services =>
                {
                    var existing = services
                        .Where(d => d.ServiceType == typeof(IConnectionMultiplexer))
                        .ToList();
                    foreach (var descriptor in existing)
                    {
                        services.Remove(descriptor);
                    }

                    // abortConnect=false → Connect() không throw; mọi lệnh sau đó mới throw,
                    // đúng hình dạng lỗi mà production gặp khi Redis rơi giữa phiên.
                    services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(
                        "127.0.0.1:1,abortConnect=false,connectTimeout=200,syncTimeout=200,connectRetry=1"));
                });
            }
        });

        _factories.Add(factory);
        return factory.CreateClient();
    }

    /// <summary>
    /// Client mới trên host vừa dựng gần nhất (cùng DI container, cùng singleton limiter) —
    /// dùng khi cần mỗi request một JWT khác mà vẫn phải đi qua đúng một instance limiter.
    /// </summary>
    private HttpClient CreateAnotherClient() => _factories[^1].CreateClient();

    private async Task SetRemainingStockAsync(Guid campaignId, long remaining)
    {
        var db = fixture.GetRedisDatabase();
        await db.StringSetAsync($"stock:{campaignId}:shard:0", remaining);
    }

    /// <summary>
    /// Ghi thẳng hai counter của ticket counter (task 2.7) để dựng một depth xác định.
    /// Đi qua enqueue thật thì depth phụ thuộc tốc độ Worker tiêu message — không kiểm soát được.
    /// </summary>
    private async Task SetQueueDepthAsync(Guid campaignId, long depth)
    {
        var db = fixture.GetRedisDatabase();
        await db.StringSetAsync($"queue:seq:{campaignId}", depth);
        await db.StringSetAsync($"queue:done:{campaignId}", 0);
    }

    private static int ReadRetryAfterSeconds(HttpResponseMessage response)
    {
        response.Headers.TryGetValues("Retry-After", out var values).Should().BeTrue(
            "mọi đường 429/503 phải mang header Retry-After (task 11.5)");

        return int.Parse(values!.First());
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
}
