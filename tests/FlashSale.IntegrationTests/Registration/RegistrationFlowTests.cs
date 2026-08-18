using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlashSale.Application.Interfaces;
using FlashSale.Infrastructure.Persistence;
using FlashSale.IntegrationTests.Fixtures;
using FlashSale.IntegrationTests.Helpers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace FlashSale.IntegrationTests.Registration;

/// <summary>
/// Task 10.2 — <c>POST /api/campaigns/{id}/register</c> (group 3).
///
/// <para>
/// Điều đáng test nhất ở đây không phải "đăng ký thành công" mà là <b>hai nguồn sự thật phải
/// khớp nhau</b>: row trong <c>registrations</c> (Postgres) và member trong Redis whitelist set.
/// Endpoint ghi cả hai, và nếu chỉ một bên thành công thì user thấy 200 nhưng hoặc mất quyền
/// priority (thiếu Redis), hoặc mất bản ghi audit (thiếu DB).
/// </para>
/// </summary>
[Collection("Integration")]
public class RegistrationFlowTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => Task.WhenAll(fixture.FlushRedisAsync(), fixture.CleanDatabaseAsync());
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Register_WritesBothPostgresRowAndRedisWhitelist()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture);
        var userId = Guid.NewGuid();
        var client = fixture.TestClient.WithAuth(userId);

        var res = await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/register", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = fixture.CreateTestScope();
        var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
        var rowExists = await db.Registrations
            .AnyAsync(r => r.UserId == userId && r.CampaignId == campaign.Id);
        rowExists.Should().BeTrue("registrations phải có row — đây là bản ghi audit");

        var whitelist = scope.ServiceProvider.GetRequiredService<IWhitelistService>();
        (await whitelist.IsWhitelistedAsync(campaign.Id, userId))
            .Should().BeTrue("Redis set phải có member — đây là thứ quyết định priority lúc enqueue");
    }

    [Fact]
    public async Task Register_IsIdempotent_SameShapeAndSingleRow()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture);
        var userId = Guid.NewGuid();
        var client = fixture.TestClient.WithAuth(userId);

        var first = await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/register", new { });
        var second = await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/register", new { });

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        second.StatusCode.Should().Be(HttpStatusCode.OK,
            "PRD:614 — register idempotent, lần lặp KHÔNG phải lỗi");

        // alreadyRegistered là cách duy nhất client phân biệt lần đầu với lần lặp; shape 200
        // giữ nguyên cả hai lần có chủ đích.
        var firstBody = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var secondBody = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        firstBody.RootElement.GetProperty("alreadyRegistered").GetBoolean().Should().BeFalse();
        secondBody.RootElement.GetProperty("alreadyRegistered").GetBoolean().Should().BeTrue();

        using var scope = fixture.CreateTestScope();
        var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
        var count = await db.Registrations
            .CountAsync(r => r.UserId == userId && r.CampaignId == campaign.Id);
        count.Should().Be(1, "UNIQUE(user_id, campaign_id) phải chặn row thứ hai");
    }

    [Fact]
    public async Task Register_ConcurrentDuplicates_AbsorbedByUniqueConstraint()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture);
        var userId = Guid.NewGuid();
        var client = fixture.TestClient.WithAuth(userId);

        // 8 request song song: nhiều request sẽ cùng qua ExistsAsync trước khi ai kịp INSERT,
        // nên UNIQUE constraint là thứ thật sự chặn. Endpoint bắt 23505 và coi như đã đăng ký.
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/register", new { })));

        responses.Should().AllSatisfy(r => r.StatusCode.Should().Be(HttpStatusCode.OK),
            "race trên UNIQUE phải được hấp thụ, không được rò ra 500");

        using var scope = fixture.CreateTestScope();
        var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
        (await db.Registrations.CountAsync(r => r.UserId == userId && r.CampaignId == campaign.Id))
            .Should().Be(1);
    }

    [Fact]
    public async Task Register_UnknownCampaign_Returns404()
    {
        var client = fixture.TestClient.WithAuth(Guid.NewGuid());

        var res = await client.PostAsJsonAsync($"/api/campaigns/{Guid.NewGuid()}/register", new { });

        res.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Register_WithoutAuth_Returns401()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture);
        // Client KHÔNG có WithAuth — DefaultRequestHeaders.Authorization bị xoá tường minh vì
        // TestClient là instance dùng chung và có thể còn token từ test trước.
        var client = fixture.TestClient;
        client.DefaultRequestHeaders.Authorization = null;

        var res = await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/register", new { });

        res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Register_RepairsRedisWhitelistWhenKeyWasLost()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture);
        var userId = Guid.NewGuid();
        var client = fixture.TestClient.WithAuth(userId);

        await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/register", new { });

        // Mô phỏng Redis mất key (evict/flush) trong khi row DB vẫn còn.
        using (var scope = fixture.CreateTestScope())
        {
            var redis = scope.ServiceProvider.GetRequiredService<IConnectionMultiplexer>();
            await redis.GetDatabase().KeyDeleteAsync($"whitelist:{campaign.Id}");
        }

        // Gọi lại: SADD nằm SAU nhánh ExistsAsync có chủ đích, nên đường "đã có row DB" vẫn
        // chạm Redis và chữa được key đã mất. Nếu SADD nằm trong nhánh !alreadyRegistered thì
        // user này vĩnh viễn mất priority mà không có lỗi nào.
        var repair = await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/register", new { });
        repair.StatusCode.Should().Be(HttpStatusCode.OK);

        using var verify = fixture.CreateTestScope();
        var whitelist = verify.ServiceProvider.GetRequiredService<IWhitelistService>();
        (await whitelist.IsWhitelistedAsync(campaign.Id, userId)).Should().BeTrue(
            "register lặp phải chữa được Redis whitelist đã mất");
    }
}
