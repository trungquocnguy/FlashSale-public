using System.Net;
using System.Net.Http.Json;
using FlashSale.Domain.Enums;
using FlashSale.Infrastructure.Persistence;
using FlashSale.IntegrationTests.Fixtures;
using FlashSale.IntegrationTests.Helpers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FlashSale.IntegrationTests.Operational;

/// <summary>
/// Task 10.2 / 11.8 — <c>PATCH /api/admin/campaigns/{id}/status</c> (task 11.4).
///
/// <para>
/// Bốn thứ spec 10.2 gọi tên: admin PAUSE được, non-admin nhận 403, transition không hợp lệ
/// nhận 409, và campaign đã pause thì ngừng nhận queue entry. Thêm hai thứ mà 11.8 yêu cầu và
/// dễ bị bỏ: <b>mọi lần đổi status phải ghi audit row</b>, và <b>reason là bắt buộc</b> — audit
/// row không nói được vì sao thì nó chỉ là tiếng ồn.
/// </para>
/// </summary>
[Collection("Integration")]
public class AdminCampaignStatusTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => Task.WhenAll(fixture.FlushRedisAsync(), fixture.CleanDatabaseAsync());
    public Task DisposeAsync() => Task.CompletedTask;

    private static string Url(Guid campaignId) => $"/api/admin/campaigns/{campaignId}/status";

    [Fact]
    public async Task Admin_CanPauseRunningCampaign_AndAuditRowIsWritten()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture);
        var client = fixture.TestClient.WithAuth(Guid.NewGuid(), role: "admin");

        var res = await client.PatchAsJsonAsync(Url(campaign.Id),
            new { status = "Paused", reason = "flash sale bị lỗi giá" });

        res.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = fixture.CreateTestScope();
        var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();

        (await db.Campaigns.AsNoTracking().FirstAsync(c => c.Id == campaign.Id))
            .Status.Should().Be(CampaignStatus.Paused);

        // 11.8: không route nào được đổi status mà không ghi audit row.
        var audit = await db.CampaignTransitions.AsNoTracking()
            .Where(t => t.CampaignId == campaign.Id)
            .OrderByDescending(t => t.CreatedAt)
            .FirstAsync();
        audit.ToStatus.Should().Be(CampaignStatus.Paused);
        audit.FromStatus.Should().Be(CampaignStatus.Active);
        audit.Reason.Should().Be("flash sale bị lỗi giá");
        audit.TriggeredBy.Should().StartWith("admin:",
            "audit phải truy được VỀ AI, không chỉ 'admin' chung chung");
    }

    [Fact]
    public async Task PausedCampaign_StopsAdmittingQueueEntries()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 100);
        var admin = fixture.TestClient.WithAuth(Guid.NewGuid(), role: "admin");

        await admin.PatchAsJsonAsync(Url(campaign.Id),
            new { status = "Paused", reason = "verify" });

        var user = fixture.TestClient.WithAuth(Guid.NewGuid());
        var queued = await user.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });

        // 409, KHÔNG 410: pause có thể mở lại nên client nên thử lại sau, khác hẳn sold_out/ended.
        queued.StatusCode.Should().Be(HttpStatusCode.Conflict,
            "campaign-lifecycle:64 — không ProcessOrderMessage nào được publish khi đang pause");
    }

    [Fact]
    public async Task NonAdmin_Gets403()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture);
        var client = fixture.TestClient.WithAuth(Guid.NewGuid(), role: "user");

        var res = await client.PatchAsJsonAsync(Url(campaign.Id),
            new { status = "Paused", reason = "không được phép" });

        res.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "403 chứ không 401: token hợp lệ nhưng thiếu quyền");
    }

    [Fact]
    public async Task DisallowedTransition_Gets409_AndLeavesStatusUnchanged()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture);
        var client = fixture.TestClient.WithAuth(Guid.NewGuid(), role: "admin");

        // Active → Ready không phải transition hợp lệ (chỉ Scheduled → Ready).
        var res = await client.PatchAsJsonAsync(Url(campaign.Id),
            new { status = "Ready", reason = "sai chiều" });

        res.StatusCode.Should().Be(HttpStatusCode.Conflict);

        using var scope = fixture.CreateTestScope();
        var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
        (await db.Campaigns.AsNoTracking().FirstAsync(c => c.Id == campaign.Id))
            .Status.Should().Be(CampaignStatus.Active,
                "transition bị từ chối phải KHÔNG đổi gì — nửa vời còn tệ hơn thất bại hẳn");

        (await db.CampaignTransitions.CountAsync(t => t.CampaignId == campaign.Id
                && t.ToStatus == CampaignStatus.Ready))
            .Should().Be(0, "transition thất bại không được ghi audit row");
    }

    [Fact]
    public async Task MissingReason_Gets400()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture);
        var client = fixture.TestClient.WithAuth(Guid.NewGuid(), role: "admin");

        var res = await client.PatchAsJsonAsync(Url(campaign.Id), new { status = "Paused" });

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "reason bắt buộc — audit row không nói được vì sao thì vô dụng");
    }

    [Fact]
    public async Task PausedCampaign_CanBeResumed()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 100);
        var admin = fixture.TestClient.WithAuth(Guid.NewGuid(), role: "admin");

        await admin.PatchAsJsonAsync(Url(campaign.Id), new { status = "Paused", reason = "tạm dừng" });
        var resume = await admin.PatchAsJsonAsync(Url(campaign.Id),
            new { status = "Active", reason = "đã sửa xong" });

        resume.StatusCode.Should().Be(HttpStatusCode.OK,
            "PAUSED → ACTIVE phải được: đây là lý do tồn tại của PAUSED thay vì CANCELLED");

        var user = fixture.TestClient.WithAuth(Guid.NewGuid());
        var queued = await user.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });
        queued.StatusCode.Should().Be(HttpStatusCode.OK,
            "resume xong thì queue phải nhận lại — nếu vẫn 409 thì cache status ở Redis chưa "
            + "được cập nhật cùng lúc với DB");
    }

    [Fact]
    public async Task CancelledCampaign_IsTerminal()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture);
        var admin = fixture.TestClient.WithAuth(Guid.NewGuid(), role: "admin");

        await admin.PatchAsJsonAsync(Url(campaign.Id),
            new { status = "Cancelled", reason = "huỷ đợt bán" });

        var reactivate = await admin.PatchAsJsonAsync(Url(campaign.Id),
            new { status = "Active", reason = "thử mở lại" });

        reactivate.StatusCode.Should().Be(HttpStatusCode.Conflict,
            "CANCELLED là terminal — mở lại được nghĩa là đơn đã refund có thể sống lại");
    }
}
