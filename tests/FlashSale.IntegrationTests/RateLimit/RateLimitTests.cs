using FlashSale.Application.Interfaces;
using FlashSale.Infrastructure.Redis;
using FlashSale.IntegrationTests.Fixtures;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace FlashSale.IntegrationTests.RateLimit;

/// <summary>
/// Task 10.2 — rate limiting trên Redis thật.
///
/// <para>
/// <b>Vì sao gọi <see cref="IRateLimiter"/> trực tiếp, KHÔNG qua HTTP:</b> đã thử dựng một
/// <c>WebApplicationFactory&lt;Program&gt;</c> thứ hai với <c>Throttling:RateLimit:Enabled</c>
/// bật, chạy song song với fixture "Integration" — thất bại với
/// <c>"The entry point exited without ever building an IHost"</c>. Hai
/// <c>WebApplicationFactory</c> của CÙNG một <c>Program</c> không sống chung được trong một
/// process test. Và <c>ThrottlingOptions</c> là singleton đọc config một lần lúc host build
/// (task 5.7) — không có cách nào bật nó lên SAU khi host của fixture "Integration" đã dựng.
/// </para>
///
/// <para>
/// Gọi <see cref="RedisRateLimitService"/> trực tiếp verify đúng thứ spec 10.2 cần: sliding
/// window trên Redis thật, ba tier độc lập, và <c>RetryAfter</c> là cửa sổ còn lại thực —
/// đúng những gì <c>RateLimitMiddleware</c> gọi, chỉ bỏ qua lớp HTTP không phải lớp cần verify.
/// Hành vi middleware map <c>RateLimitResult</c> ra 429/503 + header <c>Retry-After</c> đã được
/// verify khác — bằng SIGTERM/HTTP thật trên stack container ở Phase 3a
/// (<c>docs/journey/02-phase-3a.md</c>).
/// </para>
/// </summary>
[Collection("Integration")]
public class RateLimitTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    private IRateLimiter _sut = null!;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(fixture.FlushRedisAsync(), fixture.CleanDatabaseAsync());

        var redis = ConnectionMultiplexer.Connect(fixture.RedisConnectionString);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RateLimit:User:MaxRequests"] = "3",
                ["RateLimit:User:WindowMs"] = "10000",
                ["RateLimit:Ip:MaxRequests"] = "20",
                ["RateLimit:Ip:WindowMs"] = "1000",
                ["RateLimit:Global:MaxRequests"] = "10000",
                ["RateLimit:Global:WindowMs"] = "1000"
            })
            .Build();

        // Fallback in-memory là dependency bắt buộc (PRD DD-6 fail-closed khi Redis chết).
        // Dựng thật thay vì mock: nếu Redis container còn sống thì nhánh này không bao giờ chạy,
        // và một mock ở đây sẽ che mất trường hợp fallback bị gọi sai lúc.
        var fallback = new InMemoryRateLimiter(config, NullLogger<InMemoryRateLimiter>.Instance);

        _sut = new RedisRateLimitService(
            redis, config, NullLogger<RedisRateLimitService>.Instance, fallback);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task PerUser_FourthCheckWithinWindow_IsDenied()
    {
        var userId = Guid.NewGuid();
        var campaignId = Guid.NewGuid();

        var results = new List<bool>();
        for (int i = 0; i < 4; i++)
        {
            results.Add((await _sut.CheckUserLimitAsync(userId, campaignId)).Allowed);
        }

        results.Take(3).Should().AllSatisfy(a => a.Should().BeTrue());
        results.Skip(3).Should().AllSatisfy(a => a.Should().BeFalse(),
            "ngưỡng 3/10s: request thứ 4 trong cùng cửa sổ phải bị deny");
    }

    [Fact]
    public async Task Deny_CarriesRealRemainingWindow_NotAConstant()
    {
        var userId = Guid.NewGuid();
        var campaignId = Guid.NewGuid();

        for (int i = 0; i < 3; i++)
        {
            await _sut.CheckUserLimitAsync(userId, campaignId);
        }

        var deniedEarly = await _sut.CheckUserLimitAsync(userId, campaignId);
        deniedEarly.Allowed.Should().BeFalse();
        deniedEarly.RetryAfter.Should().NotBeNull();
        deniedEarly.RetryAfter!.Value.TotalSeconds.Should().BeGreaterThan(0)
            .And.BeLessThanOrEqualTo(10);

        // Task 11.5: RetryAfter phải là cửa sổ còn lại THỰC, không phải hằng số cứng — chờ một
        // phần cửa sổ rồi kiểm tra lại phải cho số NHỎ HƠN, không phải cùng một giá trị.
        await Task.Delay(TimeSpan.FromSeconds(4));
        var deniedLater = await _sut.CheckUserLimitAsync(userId, campaignId);
        deniedLater.RetryAfter!.Value.TotalSeconds.Should().BeLessThan(
            deniedEarly.RetryAfter.Value.TotalSeconds,
            "cửa sổ đã trôi 4s — RetryAfter phải giảm theo, nếu không nó là hằng số giả");
    }

    [Fact]
    public async Task DifferentUsers_DoNotShareTheirBudget()
    {
        var campaignId = Guid.NewGuid();

        // 4 user khác nhau cùng campaign, mỗi user 1 lần check. Nếu counter bị gộp theo
        // campaign thay vì theo (user, campaign) thì user thứ 4 sẽ bị deny dù chưa dùng gì.
        for (int i = 0; i < 4; i++)
        {
            var result = await _sut.CheckUserLimitAsync(Guid.NewGuid(), campaignId);
            result.Allowed.Should().BeTrue(
                "tier per-user phải khoá theo (userId, campaignId), không phải theo campaign");
        }
    }

    [Fact]
    public async Task DifferentCampaigns_DoNotShareOneUsersBudget()
    {
        var userId = Guid.NewGuid();

        // Cùng user, 2 campaign khác nhau. Ngân sách phải tách theo campaign — mua ở đợt sale A
        // không được ăn vào ngân sách còn lại của đợt sale B.
        for (int i = 0; i < 3; i++)
        {
            (await _sut.CheckUserLimitAsync(userId, Guid.NewGuid())).Allowed.Should().BeTrue();
        }
    }

    [Fact]
    public async Task Budget_RecoversAfterWindowFullySlides()
    {
        var userId = Guid.NewGuid();
        var campaignId = Guid.NewGuid();

        for (int i = 0; i < 3; i++)
        {
            await _sut.CheckUserLimitAsync(userId, campaignId);
        }
        (await _sut.CheckUserLimitAsync(userId, campaignId)).Allowed.Should().BeFalse();

        await Task.Delay(TimeSpan.FromSeconds(11));

        (await _sut.CheckUserLimitAsync(userId, campaignId)).Allowed.Should().BeTrue(
            "cửa sổ 10s đã trôi qua hẳn — budget phải hồi, nếu không user bị khoá vĩnh viễn "
            + "sau lần đầu vượt ngưỡng");
    }

    [Fact]
    public async Task IpTier_IsIndependentFromUserTier()
    {
        // Tier IP dùng ngưỡng riêng (20/1s) và key riêng (rl:ip:{ip}) — không liên quan campaign
        // hay userId. 5 check liên tiếp trên cùng IP phải đều pass vì dưới ngưỡng 20.
        var ip = "203.0.113.42";
        for (int i = 0; i < 5; i++)
        {
            (await _sut.CheckIpLimitAsync(ip)).Allowed.Should().BeTrue();
        }
    }
}
