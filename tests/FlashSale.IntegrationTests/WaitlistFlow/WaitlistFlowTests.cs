using System.Text.Json;
using FlashSale.Application.DTOs;
using FlashSale.Application.Messages;
using FlashSale.Application.Services;
using FlashSale.Domain.Entities;
using MassTransit;
using StackExchange.Redis;

namespace FlashSale.IntegrationTests.WaitlistFlow;

/// <summary>
/// Group 6 — waitlist end-to-end trên Postgres/Redis/RabbitMQ thật (Testcontainers).
///
/// <para>
/// Namespace là <c>WaitlistFlow</c>, KHÔNG phải <c>Waitlist</c>: một namespace tên
/// <c>FlashSale.IntegrationTests.Waitlist</c> sẽ che entity
/// <see cref="FlashSale.Domain.Entities.Waitlist"/> ở mọi file trong project này.
/// </para>
///
/// <para>
/// <b>Vì sao expiry được kích bằng <c>bus.Publish(OrderExpiryMessage)</c> chứ không qua
/// <c>IExpirySchedulerService</c>:</b> scheduler gửi vào <c>order-expiry-delay-now</c>, và
/// fixture KHÔNG khai báo ba delay queue TTL+DLX (chỉ
/// <c>MassTransitExtensions.AddMessagingConsumer</c> của Worker khai báo) — đó là task 9.3
/// và là nguyên nhân <c>ExpiryFlowTests</c> đang đỏ từ trước. Message gửi vào queue không
/// tồn tại bị broker bỏ im lặng, nên kích qua scheduler ở đây sẽ cho một test xanh/đỏ vì
/// lý do không liên quan tới waitlist. Publish thẳng vào exchange message-type đi đúng vào
/// queue <c>order-expiry</c> mà <c>OrderExpiryConsumer</c> đang lắng nghe: consumer thật,
/// DB thật, chỉ bỏ qua chặng chờ TTL.
/// </para>
/// </summary>
[Collection("Integration")]
public class WaitlistFlowTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => Task.WhenAll(fixture.FlushRedisAsync(), fixture.CleanDatabaseAsync());
    public Task DisposeAsync() => Task.CompletedTask;

    // ─── 6.4 — opt-in endpoint ────────────────────────────────────────────────

    [Fact]
    public async Task PostWaitlist_Twice_IsIdempotent_AndInsertsExactlyOneRow()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 5, shardCount: 1);
        var userId = Guid.NewGuid();

        var client = fixture.CreateClient().WithAuth(userId);

        var first = await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/waitlist", new { });
        var second = await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/waitlist", new { });

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        second.StatusCode.Should().Be(HttpStatusCode.OK);

        var firstBody = await first.Content.ReadFromJsonAsync<JsonElement>();
        var secondBody = await second.Content.ReadFromJsonAsync<JsonElement>();

        firstBody.GetProperty("waitlisted").GetBoolean().Should().BeTrue();
        firstBody.GetProperty("position").GetInt32().Should().Be(1);

        // Lần hai phải trả VỊ TRÍ HIỆN TẠI, không phải một chỗ mới ở cuối hàng.
        secondBody.GetProperty("position").GetInt32().Should().Be(1);

        // UNIQUE(user_id, campaign_id) chặn ở tầng DB; assert row count để chắc endpoint
        // đạt idempotency ở happy path chứ không nhờ exception.
        using var scope = fixture.CreateTestScope();
        var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
        int rows = await db.Waitlists.CountAsync(w => w.UserId == userId && w.CampaignId == campaign.Id);
        rows.Should().Be(1);
    }

    [Fact]
    public async Task PostWaitlist_OnUnknownCampaign_Returns404_NotServerError()
    {
        // waitlist.campaign_id có FK sang campaigns: nếu endpoint INSERT trước khi check,
        // đây sẽ là 500 từ tầng DB thay vì 404.
        var client = fixture.CreateClient().WithAuth(Guid.NewGuid());

        var response = await client.PostAsJsonAsync($"/api/campaigns/{Guid.NewGuid()}/waitlist", new { });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PostWaitlist_WithoutJwt_Returns401()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 5, shardCount: 1);

        var client = fixture.CreateClient(); // không gắn Authorization

        var response = await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/waitlist", new { });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // ─── 6.5 — hook trên đường EXPIRY (không phải đường payment) ───────────────

    [Fact]
    public async Task OrderExpiry_ReleasesStock_ThenOffersOldestWaitlistEntry_AtHighPriority()
    {
        // shardCount 1 có chủ đích: với stock 1 trên 4 shard, InitializeStockAsync đặt hết
        // phần dư vào shard CUỐI ([0,0,0,1]) còn DecrementStockAsync route theo hash userId,
        // nên 75% lần chạy sẽ trượt vào shard rỗng (PRD DD-1 — đang làm
        // PaymentSagaTests.PaymentFail_NewUserCanBuyReleasedStock đỏ). Test này nói về
        // waitlist, không về sharding, nên loại biến đó ra khỏi phép đo.
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 1, shardCount: 1);
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        var userC = Guid.NewGuid();

        // A lấy đơn vị stock cuối cùng → campaign SOLD_OUT.
        var clientA = fixture.CreateClient().WithAuth(userA);
        await clientA.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/queue", new { });
        (await fixture.WaitForOrderAsync(campaign.Id, userA, TimeSpan.FromSeconds(10)))
            .Should().BeTrue("A phải có order RESERVED trước khi test nói về expiry");

        // B rồi C opt-in — thứ tự này là thứ tự FIFO mà dequeue phải tôn trọng.
        await fixture.CreateClient().WithAuth(userB)
            .PostAsJsonAsync($"/api/campaigns/{campaign.Id}/waitlist", new { });
        await Task.Delay(50); // tách registered_at của B và C ra khỏi nhau một cách rõ ràng
        await fixture.CreateClient().WithAuth(userC)
            .PostAsJsonAsync($"/api/campaigns/{campaign.Id}/waitlist", new { });

        Guid orderAId;
        using (var scope = fixture.CreateTestScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
            orderAId = (await db.Orders.AsNoTracking().FirstAsync(o => o.UserId == userA)).Id;
        }

        // Probe dựng SAU khi order của A tồn tại → mọi ProcessOrderMessage nó thấy đều là
        // message do waitlist sinh ra, không phải message /queue của A.
        using var probe = new AmqpPriorityProbe(fixture.CreateRawAmqpConnection());

        // Act — đúng đường expiry: OrderExpiryConsumer nhận OrderExpiryMessage.
        await fixture.Services.GetRequiredService<IBus>().Publish(new OrderExpiryMessage(
            orderAId, campaign.Id, userA,
            ReEnqueueCount: 0,
            ScheduledFor: DateTimeOffset.UtcNow));

        (await fixture.WaitForOrderStatusAsync(orderAId, OrderStatus.Cancelled, TimeSpan.FromSeconds(15)))
            .Should().BeTrue("expiry consumer phải cancel order RESERVED");

        // B — người chờ lâu nhất — phải được offer, và round_count phải tăng.
        var offered = await WaitForWaitlistAsync(
            userB, campaign.Id, WaitlistStatus.Notified, TimeSpan.FromSeconds(15));
        offered.Should().NotBeNull("entry cũ nhất phải được dequeue sau khi stock được nhả");
        offered!.RoundCount.Should().Be(1);
        offered.NotifiedAt.Should().NotBeNull();

        using (var scope = fixture.CreateTestScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();

            // C vẫn nguyên vị trí: một lần nhả stock chỉ gọi MỘT người.
            var entryC = await db.Waitlists.AsNoTracking()
                .FirstAsync(w => w.UserId == userC && w.CampaignId == campaign.Id);
            entryC.Status.Should().Be(WaitlistStatus.Waiting);
            entryC.RoundCount.Should().Be(0);
        }

        // AMQP property, không phải field trong payload: broker sắp thứ tự theo property.
        var observed = await probe.WaitForMessageAsync(TimeSpan.FromSeconds(15));
        observed.Should().NotBeNull("waitlist offer phải publish một ProcessOrderMessage");
        observed!.Value.Body.Should().Contain(userB.ToString());
        observed.Value.Priority.Should().Be(
            MessagePriority.High,
            "user đã chờ một lượt không được xếp lại sau dòng người mới đến");
        observed.Value.Body.Should().MatchRegex(
            "\"[fF]romWaitlist\"\\s*:\\s*true",
            "consumer cần phân biệt được message này với message từ POST /queue");

        // Và bằng chứng cuối: stock thật sự về tay B — order của B được tạo từ message trên.
        (await fixture.WaitForOrderAsync(campaign.Id, userB, TimeSpan.FromSeconds(15)))
            .Should().BeTrue("offer phải dẫn tới order thật, không chỉ là một dòng log");
    }

    [Fact]
    public async Task WaitlistOffer_PublishesWaitlistOfferSseEvent_OnUserChannel()
    {
        // SSE là kênh DUY NHẤT nói cho user biết họ được gọi lại — không có event này thì
        // offer 5 phút trôi qua mà user không biết gì.
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 2, shardCount: 1);
        var userId = Guid.NewGuid();

        await fixture.CreateClient().WithAuth(userId)
            .PostAsJsonAsync($"/api/campaigns/{campaign.Id}/waitlist", new { });

        var subscriber = fixture.Services.GetRequiredService<IConnectionMultiplexer>().GetSubscriber();
        var offerReceived = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        // Cùng channel còn có your_turn (do OrderProcessingConsumer bắn sau khi tạo order),
        // nên chỉ hoàn thành TCS khi đúng event cần tìm.
        await subscriber.SubscribeAsync(RedisChannel.Literal($"sse:{userId}"), (_, value) =>
        {
            string raw = value.ToString();
            if (raw.Contains(SseEventTypes.WaitlistOffer))
            {
                offerReceived.TrySetResult(raw);
            }
        });

        try
        {
            using var scope = fixture.CreateTestScope();
            var waitlistService = scope.ServiceProvider.GetRequiredService<WaitlistService>();
            await waitlistService.TryDequeueAndNotifyAsync(campaign.Id);

            var completed = await Task.WhenAny(offerReceived.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            completed.Should().Be(offerReceived.Task, "waitlist_offer phải tới channel sse:{userId}");

            using var json = JsonDocument.Parse(await offerReceived.Task);
            var payload = json.RootElement.GetProperty("payload");

            payload.GetProperty("event").GetString().Should().Be(SseEventTypes.WaitlistOffer);
            payload.GetProperty("campaignId").GetGuid().Should().Be(campaign.Id);
            payload.GetProperty("round").GetInt32().Should().Be(1);

            // Deadline nói cho user phải khớp cửa sổ mà expiry consumer thực thi (Order.ExpiresAt).
            payload.GetProperty("deadlineSeconds").GetInt32()
                .Should().Be(WaitlistService.OfferDeadlineSeconds);
        }
        finally
        {
            await subscriber.UnsubscribeAsync(RedisChannel.Literal($"sse:{userId}"));
        }
    }

    // ─── Cap 3 vòng ───────────────────────────────────────────────────────────

    [Fact]
    public async Task ThreeOffers_ExpireTheEntry_AndNoFourthOfferIsEverPublished()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 5, shardCount: 1);
        var userId = Guid.NewGuid();

        await fixture.CreateClient().WithAuth(userId)
            .PostAsJsonAsync($"/api/campaigns/{campaign.Id}/waitlist", new { });

        using var probe = new AmqpPriorityProbe(fixture.CreateRawAmqpConnection());

        for (int round = 1; round <= Waitlist.MaxRounds; round++)
        {
            using (var scope = fixture.CreateTestScope())
            {
                var waitlistService = scope.ServiceProvider.GetRequiredService<WaitlistService>();
                await waitlistService.TryDequeueAndNotifyAsync(campaign.Id);
            }

            var entry = await WaitForWaitlistAsync(userId, campaign.Id, null, TimeSpan.FromSeconds(10));
            entry.Should().NotBeNull();
            entry!.RoundCount.Should().Be(round);

            if (round < Waitlist.MaxRounds)
            {
                entry.Status.Should().Be(WaitlistStatus.Notified);

                // User không pay → quay lại hàng chờ cho vòng sau.
                using var resetScope = fixture.CreateTestScope();
                var db = resetScope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
                var tracked = await db.Waitlists
                    .FirstAsync(w => w.UserId == userId && w.CampaignId == campaign.Id);
                tracked.ResetToWaiting();
                await db.SaveChangesAsync();
            }
        }

        // Vòng thứ 3 KHÔNG trả về Notified: MarkNotified đóng entry lại ngay khi chạm cap.
        using (var scope = fixture.CreateTestScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
            var final = await db.Waitlists.AsNoTracking()
                .FirstAsync(w => w.UserId == userId && w.CampaignId == campaign.Id);
            final.Status.Should().Be(WaitlistStatus.Expired);
            final.RoundCount.Should().Be(Waitlist.MaxRounds);
        }

        // Lần gọi thứ 4: không còn ai eligible.
        using (var scope = fixture.CreateTestScope())
        {
            var waitlistService = scope.ServiceProvider.GetRequiredService<WaitlistService>();
            await waitlistService.TryDequeueAndNotifyAsync(campaign.Id);
        }

        // Đúng 3 message, không phải 4 — đọc thẳng từ broker.
        for (int i = 1; i <= Waitlist.MaxRounds; i++)
        {
            var msg = await probe.WaitForMessageAsync(TimeSpan.FromSeconds(15));
            msg.Should().NotBeNull($"offer vòng {i} phải có message");
            msg!.Value.Priority.Should().Be(MessagePriority.High);
        }

        var fourth = await probe.WaitForMessageAsync(TimeSpan.FromSeconds(3));
        fourth.Should().BeNull("entry đã EXPIRED thì không bao giờ được offer lần thứ 4");
    }

    [Fact]
    public async Task Claim_SkipsEntryAtRoundCap_EvenWhenItsStatusIsStillWaiting()
    {
        // status='WAITING' AND round_count < 3 là MỘT phép AND. Nếu câu claim chỉ lọc theo
        // status, một entry Waiting đã dùng hết 3 vòng sẽ được offer mãi mãi. Row này được
        // ghi thẳng bằng SQL vì domain không cho tạo ra trạng thái đó — và đó chính là lý do
        // predicate round_count phải nằm trong SQL, không chỉ trong domain.
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 5, shardCount: 1);
        var capped = Guid.NewGuid();
        var eligible = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        // Capped đăng ký TRƯỚC → nếu chỉ ORDER BY registered_at thì nó sẽ được chọn.
        await InsertWaitlistRowAsync(capped, campaign.Id, Waitlist.MaxRounds, WaitlistStatus.Waiting, now.AddMinutes(-10));
        await InsertWaitlistRowAsync(eligible, campaign.Id, 0, WaitlistStatus.Waiting, now.AddMinutes(-1));

        using var scope = fixture.CreateTestScope();
        var repo = scope.ServiceProvider.GetRequiredService<IWaitlistRepository>();

        var claimed = await repo.TryClaimNextAsync(campaign.Id);

        claimed.Should().NotBeNull();
        claimed!.UserId.Should().Be(eligible, "entry đã hết 3 vòng phải bị bỏ qua dù status vẫn WAITING");

        // Nhả transaction claim ngay, đừng để lock sống qua hết test.
        await repo.UpdateAsync(claimed);
    }

    [Fact]
    public async Task TwoConcurrentClaims_NeverClaimTheSameEntry_SkipLocked()
    {
        // Đây là bằng chứng cho FOR UPDATE SKIP LOCKED. Nếu thiếu SKIP LOCKED, worker thứ hai
        // sẽ BLOCK trên row đang bị worker thứ nhất giữ (test treo tới timeout); nếu thiếu cả
        // transaction bao quanh claim→update thì cả hai cùng claim một entry và một user bị
        // offer hai lần.
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 5, shardCount: 1);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await InsertWaitlistRowAsync(first, campaign.Id, 0, WaitlistStatus.Waiting, now.AddMinutes(-10));
        await InsertWaitlistRowAsync(second, campaign.Id, 0, WaitlistStatus.Waiting, now.AddMinutes(-5));

        using var scopeA = fixture.CreateTestScope();
        using var scopeB = fixture.CreateTestScope();

        var repoA = scopeA.ServiceProvider.GetRequiredService<IWaitlistRepository>();
        var repoB = scopeB.ServiceProvider.GetRequiredService<IWaitlistRepository>();

        // A claim và GIỮ lock (transaction chưa commit vì chưa gọi UpdateAsync).
        var claimedA = await repoA.TryClaimNextAsync(campaign.Id);
        claimedA.Should().NotBeNull();
        claimedA!.UserId.Should().Be(first);

        // B chạy trong khi A còn giữ lock → phải nhảy qua row của A, không chờ.
        var claimB = repoB.TryClaimNextAsync(campaign.Id);
        var winner = await Task.WhenAny(claimB, Task.Delay(TimeSpan.FromSeconds(10)));
        winner.Should().Be(claimB, "SKIP LOCKED nghĩa là không chờ row đang bị giữ");

        var claimedB = await claimB;
        claimedB.Should().NotBeNull("còn một entry eligible khác, B không được về tay không");
        claimedB!.UserId.Should().Be(second);
        claimedB.UserId.Should().NotBe(claimedA.UserId, "hai worker không bao giờ được claim trùng entry");

        await repoA.UpdateAsync(claimedA);
        await repoB.UpdateAsync(claimedB);
    }

    // ─── 6.3 — điều kiện ENDED là một phép AND ────────────────────────────────

    [Fact]
    public async Task Drained_AndSoldOut_EndsCampaign_WithAuditRow_AndRedisEnded()
    {
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 3, shardCount: 1);
        string statusKey = $"campaign:{campaign.Id}:status";

        using (var scope = fixture.CreateTestScope())
        {
            var campaignRepo = scope.ServiceProvider.GetRequiredService<ICampaignRepository>();
            var stockService = scope.ServiceProvider.GetRequiredService<IStockService>();

            var loaded = await campaignRepo.GetByIdAsync(campaign.Id);
            var soldOut = loaded!.MarkSoldOut("worker:sold-out", "Hết stock");
            await campaignRepo.ApplyTransitionAsync(campaign.Id, soldOut);

            await stockService.SetCampaignStatusAsync(campaign.Id, CampaignStatus.SoldOut);
        }

        // Enum → cache string: "SOLD_OUT", KHÔNG phải "SoldOut". CampaignStatusMiddreware và
        // check_sold_out.lua đều so sánh chuỗi UPPER_SNAKE — lệch ở đây là lỗi im lặng, guard
        // sold-out chỉ đơn giản ngừng khớp.
        (await fixture.GetRedisDatabase().StringGetAsync(statusKey)).ToString()
            .Should().Be("SOLD_OUT");

        // Act — waitlist rỗng + campaign đã SOLD_OUT.
        using (var scope = fixture.CreateTestScope())
        {
            var waitlistService = scope.ServiceProvider.GetRequiredService<WaitlistService>();
            await waitlistService.TryDequeueAndNotifyAsync(campaign.Id);
        }

        using (var scope = fixture.CreateTestScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();

            var refreshed = await db.Campaigns.AsNoTracking().FirstAsync(c => c.Id == campaign.Id);
            refreshed.Status.Should().Be(CampaignStatus.Ended);

            // PRD P1-11: mỗi transition một audit row, biết ai/khi nào/vì sao.
            var transitions = await db.CampaignTransitions.AsNoTracking()
                .Where(t => t.CampaignId == campaign.Id)
                .OrderBy(t => t.CreatedAt)
                .ToListAsync();

            transitions.Should().HaveCount(2);
            transitions[0].FromStatus.Should().Be(CampaignStatus.Active);
            transitions[0].ToStatus.Should().Be(CampaignStatus.SoldOut);
            transitions[1].FromStatus.Should().Be(CampaignStatus.SoldOut);
            transitions[1].ToStatus.Should().Be(CampaignStatus.Ended);
            transitions[1].TriggeredBy.Should().Be("waitlist:drained");
            transitions[1].Reason.Should().NotBeNullOrWhiteSpace();
        }

        (await fixture.GetRedisDatabase().StringGetAsync(statusKey)).ToString()
            .Should().Be("ENDED");
    }

    [Fact]
    public async Task Drained_ButStillActive_DoesNotEndCampaign_AndWritesNoAuditRow()
    {
        // Nửa điều kiện dễ bị bỏ: waitlist rỗng là trạng thái BÌNH THƯỜNG của gần như mọi
        // campaign trước khi hết hàng. Bỏ điều kiện SOLD_OUT sẽ kết thúc campaign đang bán.
        var campaign = await TestDataBuilder.CreateActiveCampaignAsync(fixture, stock: 3, shardCount: 1);
        string statusKey = $"campaign:{campaign.Id}:status";

        using (var scope = fixture.CreateTestScope())
        {
            var waitlistService = scope.ServiceProvider.GetRequiredService<WaitlistService>();
            await waitlistService.TryDequeueAndNotifyAsync(campaign.Id);
        }

        using (var scope = fixture.CreateTestScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();

            var refreshed = await db.Campaigns.AsNoTracking().FirstAsync(c => c.Id == campaign.Id);
            refreshed.Status.Should().Be(CampaignStatus.Active);

            (await db.CampaignTransitions.AsNoTracking()
                .CountAsync(t => t.CampaignId == campaign.Id))
                .Should().Be(0, "không đổi status thì không được ghi audit row");
        }

        (await fixture.GetRedisDatabase().StringGetAsync(statusKey)).ToString()
            .Should().Be("ACTIVE");
    }

    // ─── helpers ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Poll entry waitlist tới khi đạt <paramref name="expected"/> (null = chỉ cần tồn tại
    /// và đã rời khỏi WAITING), hoặc hết timeout. Dequeue chạy trong consumer nền nên
    /// đọc một lần ngay sau khi publish là điều kiện chạy đua.
    /// </summary>
    private async Task<Waitlist?> WaitForWaitlistAsync(
        Guid userId, Guid campaignId, WaitlistStatus? expected, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        Waitlist? last = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            using var scope = fixture.CreateTestScope();
            var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
            last = await db.Waitlists.AsNoTracking()
                .FirstOrDefaultAsync(w => w.UserId == userId && w.CampaignId == campaignId);

            if (last is not null)
            {
                if (expected is null && last.Status != WaitlistStatus.Waiting)
                {
                    return last;
                }
                if (expected is not null && last.Status == expected)
                {
                    return last;
                }
            }

            await Task.Delay(100);
        }

        return last;
    }

    private async Task InsertWaitlistRowAsync(
        Guid userId, Guid campaignId, int roundCount, WaitlistStatus status, DateTimeOffset registeredAt)
    {
        using var scope = fixture.CreateTestScope();
        var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();

        string statusText = status.ToString();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO waitlist (id, user_id, campaign_id, registered_at, notified_at, round_count, status)
            VALUES ({Guid.NewGuid()}, {userId}, {campaignId}, {registeredAt}, NULL, {roundCount}, {statusText})
            """);
    }
}
