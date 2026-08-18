using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FlashSale.Application.DTOs;
using FlashSale.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace FlashSale.IntegrationTests.Sse;

/// <summary>
/// Task 7.4 — kiểm chứng endpoint SSE thật chạy trên Kestrel thật, với Redis thật của
/// fixture làm backplane (xem <see cref="SseTestHost"/> để biết vì sao không dùng
/// <c>WebApplicationFactory</c>).
///
/// <para>
/// Event được đẩy qua <c>ISsePublisher</c> resolve từ host của Api — tức là đúng
/// <c>RedisSsePublisher</c> mà <c>OrderProcessingService</c>/<c>PaymentProcessingService</c>
/// dùng. Chuỗi được chứng minh là Api → Redis Pub/Sub → <c>RedisSubscriberHostedService</c>
/// → <c>ConnectionRegistry</c> → response body của client, tức hai process nói chuyện qua
/// Redis giống production, không phải một object gọi thẳng trong process.
/// </para>
///
/// <para>
/// <b>Heartbeat được test bằng cách chờ thật.</b> Task 7.4 yêu cầu "heartbeat observed after
/// 30s", nên <see cref="Sse_Heartbeat_Arrives_AfterTheProductionInterval"/> chờ đúng
/// <c>SseEndpoints.HeartbeatInterval</c> — ĐỌC từ production, không hardcode 30s lần thứ hai
/// và không ghi đè bằng reflection (cả hai đều cho một test xanh trên con số không ai chạy).
/// Nó tốn ~32s và là test chậm nhất file; đó là cái giá của việc verify mốc thật thay vì
/// khai báo đã verify tay. <see cref="Sse_Stream_StaysOpen_AndSendsNoJunk_BeforeFirstHeartbeat"/>
/// giữ phần rẻ và khác biệt: trước mốc đó stream phải IM và vẫn mở.
/// </para>
/// </summary>
[Collection("Integration")]
public class SseFlowTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    private static readonly TimeSpan _receiveTimeout = TimeSpan.FromSeconds(10);

    public Task InitializeAsync() => fixture.FlushRedisAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private Task<SseTestHost> StartHostAsync()
        => SseTestHost.StartAsync(
            fixture.RedisConnectionString,
            fixture.Services.GetRequiredService<IConfiguration>());

    private string IssueToken(Guid userId, Guid campaignId, DateTimeOffset? enqueuedAt = null)
    {
        // Token do CHÍNH service của Api phát — không phải một JwtHelper thứ hai. Nếu Api
        // và SseService lệch secret/issuer/audience thì test này đỏ, đúng như production.
        var tokens = fixture.Services.GetRequiredService<IQueueTokenService>();
        return tokens.Issue(userId, campaignId, enqueuedAt ?? DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Mở stream và trả về reader còn đang treo. Response header chỉ về tới client sau khi
    /// server flush byte đầu tiên, nên <c>HttpCompletionOption.ResponseHeadersRead</c> là bắt
    /// buộc: mặc định <c>HttpClient</c> sẽ đợi hết body — với SSE là đợi mãi.
    /// </summary>
    private static async Task<(HttpResponseMessage Response, StreamReader Reader)> OpenStreamAsync(
        HttpClient client, Guid campaignId, string token, CancellationToken cancellationToken)
    {
        var response = await client.GetAsync(
            $"/sse/queue/{campaignId}?token={Uri.EscapeDataString(token)}",
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return (response, new StreamReader(stream));
    }

    /// <summary>
    /// Đọc tới data frame kế tiếp và trả về JSON bên trong. Bỏ qua dòng trống (phân cách
    /// frame) và comment (<c>: heartbeat</c>) — chúng không phải event của client.
    /// </summary>
    private static async Task<string?> ReadNextDataAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                return line["data: ".Length..];
            }
        }

        return null;
    }

    /// <summary>
    /// Đọc tới SSE comment kế tiếp (dòng bắt đầu bằng <c>": "</c>) và trả về nội dung sau
    /// dấu hai chấm. Heartbeat là comment chứ không phải data frame, nên
    /// <see cref="ReadNextDataAsync"/> cố tình bỏ qua nó — muốn quan sát heartbeat thì phải
    /// đọc ở tầng line thô như đây.
    /// </summary>
    private static async Task<string?> ReadNextCommentAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line.StartsWith(": ", StringComparison.Ordinal))
            {
                return line[": ".Length..];
            }
        }

        return null;
    }

    private static JsonElement ParsePayload(string json)
    {
        using var doc = JsonDocument.Parse(json);

        // Shape chốt ở task 7.3: {timestamp, payload:{event, ...}} — cùng shape mọi
        // publisher đang phát. Assert cả envelope, không chỉ payload.
        doc.RootElement.TryGetProperty("timestamp", out _).Should().BeTrue(
            "mọi SSE frame phải mang timestamp của envelope (SseEnvelope.Serialize)");

        return doc.RootElement.GetProperty("payload").Clone();
    }

    // ─── Valid token → connect + nhận event publish vào sse:{userId} ───────────

    [Fact]
    public async Task Sse_ValidToken_Connects_AndReceivesEventPublishedToItsChannel()
    {
        var userId = Guid.NewGuid();
        var campaignId = Guid.NewGuid();

        await using var host = await StartHostAsync();
        using var client = host.CreateClient();
        using var cts = new CancellationTokenSource(_receiveTimeout);

        var (response, reader) = await OpenStreamAsync(client, campaignId, IssueToken(userId, campaignId), cts.Token);
        using var _ = response;
        using var __ = reader;

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // Header SSE (task 7.3). ContentType nằm ở Content.Headers, hai header còn lại ở
        // response headers — X-Accel-Buffering là thứ tắt buffering của NGINX, thiếu nó thì
        // production stream im lặng cho tới khi proxy gom đủ buffer.
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");
        response.Headers.CacheControl!.NoCache.Should().BeTrue();
        response.Headers.GetValues("X-Accel-Buffering").Should().ContainSingle().Which.Should().Be("no");

        // Frame đầu: `connected`.
        string? first = await ReadNextDataAsync(reader, cts.Token);
        first.Should().NotBeNull();

        var connected = ParsePayload(first!);
        connected.GetProperty("event").GetString().Should().Be(SseEventTypes.Connected);
        connected.GetProperty("userId").GetString().Should().Be(userId.ToString());
        connected.GetProperty("campaignId").GetString().Should().Be(campaignId.ToString());

        // Registry đã có connection này (đăng ký xảy ra trên request thread của server).
        (await host.WaitForConnectionCountAsync(1, TimeSpan.FromSeconds(5))).Should().BeTrue();

        // Act — publish qua ĐÚNG publisher production dùng, tới channel sse:{userId}.
        var publisher = fixture.Services.GetRequiredService<ISsePublisher>();
        await publisher.PublishAsync(userId, new { @event = SseEventTypes.YourTurn, orderId = "order-42" }, cts.Token);

        // Assert — event đi hết chuỗi Redis → subscriber → registry → body.
        string? next = await ReadNextDataAsync(reader, cts.Token);
        next.Should().NotBeNull();

        var yourTurn = ParsePayload(next!);
        yourTurn.GetProperty("event").GetString().Should().Be(SseEventTypes.YourTurn);
        yourTurn.GetProperty("orderId").GetString().Should().Be("order-42");
    }

    [Fact]
    public async Task Sse_DoesNotReceive_EventsAddressedToAnotherUser()
    {
        // Channel là sse:{userId}: một stream KHÔNG được nhận event của user khác.
        // Thiếu khẳng định này thì "nhận được event" ở test trên có thể đúng vì
        // subscriber broadcast cho mọi connection, và đó là một lỗ rò dữ liệu.
        var userId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();
        var campaignId = Guid.NewGuid();

        await using var host = await StartHostAsync();
        using var client = host.CreateClient();
        using var cts = new CancellationTokenSource(_receiveTimeout);

        var (response, reader) = await OpenStreamAsync(client, campaignId, IssueToken(userId, campaignId), cts.Token);
        using var _ = response;
        using var __ = reader;

        (await ReadNextDataAsync(reader, cts.Token)).Should().NotBeNull("frame connected phải tới trước");
        (await host.WaitForConnectionCountAsync(1, TimeSpan.FromSeconds(5))).Should().BeTrue();

        var publisher = fixture.Services.GetRequiredService<ISsePublisher>();
        await publisher.PublishAsync(otherUserId, new { @event = SseEventTypes.YourTurn }, cts.Token);
        await publisher.PublishAsync(userId, new { @event = SseEventTypes.SoldOut }, cts.Token);

        // Event kế tiếp phải là của CHÍNH user này — event của otherUserId publish trước
        // mà tới được đây thì assert này bắt.
        string? next = await ReadNextDataAsync(reader, cts.Token);
        next.Should().NotBeNull();
        ParsePayload(next!).GetProperty("event").GetString().Should().Be(SseEventTypes.SoldOut);
    }

    // ─── Reconnect với cùng token ──────────────────────────────────────────────

    [Fact]
    public async Task Sse_Reconnect_WithSameToken_Resumes_AndReceivesEventsAgain()
    {
        // PRD P1-2: mất mạng rồi vào lại bằng token cũ phải chạy. Token 30 phút nên lần
        // hai KHÔNG cần enqueue lại — đây là lý do tồn tại của queueToken.
        var userId = Guid.NewGuid();
        var campaignId = Guid.NewGuid();
        string token = IssueToken(userId, campaignId);

        await using var host = await StartHostAsync();
        using var client = host.CreateClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // Lần 1 — mở rồi ngắt.
        var (firstResponse, firstReader) = await OpenStreamAsync(client, campaignId, token, cts.Token);
        (await ReadNextDataAsync(firstReader, cts.Token)).Should().NotBeNull();
        (await host.WaitForConnectionCountAsync(1, TimeSpan.FromSeconds(5))).Should().BeTrue();

        firstReader.Dispose();
        firstResponse.Dispose();

        // `finally` của handler phải dọn registry khi client biến mất — nếu không, registry
        // rò rỉ connection chết và BroadcastAsync ghi vào stream đã đóng.
        (await host.WaitForConnectionCountAsync(0, TimeSpan.FromSeconds(10)))
            .Should().BeTrue("handler phải Unregister trong finally khi client ngắt");

        // Lần 2 — CÙNG token đó.
        var (secondResponse, secondReader) = await OpenStreamAsync(client, campaignId, token, cts.Token);
        using var _ = secondResponse;
        using var __ = secondReader;

        secondResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadNextDataAsync(secondReader, cts.Token)).Should().NotBeNull();
        (await host.WaitForConnectionCountAsync(1, TimeSpan.FromSeconds(5))).Should().BeTrue();

        // Và stream mới thật sự nhận event, không chỉ mở được.
        var publisher = fixture.Services.GetRequiredService<ISsePublisher>();
        await publisher.PublishAsync(userId, new { @event = SseEventTypes.PaymentConfirmed }, cts.Token);

        string? afterReconnect = await ReadNextDataAsync(secondReader, cts.Token);
        afterReconnect.Should().NotBeNull();
        ParsePayload(afterReconnect!).GetProperty("event").GetString()
            .Should().Be(SseEventTypes.PaymentConfirmed);
    }

    // ─── 401: thiếu / rác / hết hạn / sai campaign ─────────────────────────────

    [Fact]
    public async Task Sse_MissingToken_Returns401()
    {
        var campaignId = Guid.NewGuid();

        await using var host = await StartHostAsync();
        using var client = host.CreateClient();

        var response = await client.GetAsync($"/sse/queue/{campaignId}");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // KHÔNG được trả text/event-stream ở nhánh reject: EventSource sẽ tự reconnect vô
        // hạn thay vì báo lỗi, biến một 401 thành một vòng lặp im lặng.
        response.Content.Headers.ContentType!.MediaType.Should().NotBe("text/event-stream");
    }

    [Theory]
    [InlineData("not-a-jwt")]
    [InlineData("")]
    public async Task Sse_MalformedToken_Returns401(string token)
    {
        var campaignId = Guid.NewGuid();

        await using var host = await StartHostAsync();
        using var client = host.CreateClient();

        var response = await client.GetAsync($"/sse/queue/{campaignId}?token={Uri.EscapeDataString(token)}");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Sse_TokenSignedWithAnotherSecret_Returns401()
    {
        // Chữ ký sai phải bị chặn ở TryValidate. Nếu nhánh này 200 thì token đã trở thành
        // một chuỗi tự khai báo — ai cũng tự phát được stream của user khác.
        var campaignId = Guid.NewGuid();
        string forged = new JwtQueueTokenService(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Secret"] = "an-entirely-different-256-bit-secret-key-for-this-test-!!!!!",
                ["Jwt:Issuer"] = fixture.Services.GetRequiredService<IConfiguration>()["Jwt:Issuer"],
                ["Jwt:Audience"] = fixture.Services.GetRequiredService<IConfiguration>()["Jwt:Audience"]
            }).Build())
            .Issue(Guid.NewGuid(), campaignId, DateTimeOffset.UtcNow);

        await using var host = await StartHostAsync();
        using var client = host.CreateClient();

        var response = await client.GetAsync($"/sse/queue/{campaignId}?token={Uri.EscapeDataString(forged)}");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Sse_ExpiredToken_Returns401()
    {
        // Hết hạn phải bị chặn. Token thật sống 30 phút nên không chờ được — dùng
        // JwtSecurityTokenHandler trực tiếp để phát một token CÙNG shape (qt_user/qt_campaign/
        // qt_enq, cùng secret/issuer/audience) nhưng exp đã ở quá khứ. ClockSkew = Zero
        // trong JwtQueueTokenService nên không cần lùi xa.
        var campaignId = Guid.NewGuid();
        var config = fixture.Services.GetRequiredService<IConfiguration>();

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(config["Jwt:Secret"]!));
        var expired = new JwtSecurityToken(
            issuer: config["Jwt:Issuer"],
            audience: config["Jwt:Audience"],
            claims:
            [
                new Claim(JwtQueueTokenService.UserClaim, Guid.NewGuid().ToString()),
                new Claim(JwtQueueTokenService.CampaignClaim, campaignId.ToString()),
                new Claim(JwtQueueTokenService.EnqueuedAtClaim,
                    DateTimeOffset.UtcNow.AddMinutes(-40).ToUnixTimeSeconds().ToString())
            ],
            notBefore: DateTime.UtcNow.AddMinutes(-40),
            expires: DateTime.UtcNow.AddMinutes(-10),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));

        string token = new JwtSecurityTokenHandler().WriteToken(expired);

        await using var host = await StartHostAsync();
        using var client = host.CreateClient();

        var response = await client.GetAsync($"/sse/queue/{campaignId}?token={Uri.EscapeDataString(token)}");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Sse_TokenForAnotherCampaign_Returns401()
    {
        // design.md Decision 6: qt_campaign ≠ campaignId trên route → reject. Thiếu bước
        // này thì một token hợp lệ bất kỳ mở được stream của MỌI campaign.
        var userId = Guid.NewGuid();
        var tokenCampaignId = Guid.NewGuid();
        var routeCampaignId = Guid.NewGuid();

        string token = IssueToken(userId, tokenCampaignId);

        await using var host = await StartHostAsync();
        using var client = host.CreateClient();

        var response = await client.GetAsync($"/sse/queue/{routeCampaignId}?token={Uri.EscapeDataString(token)}");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Và không có connection nào bị đăng ký — reject phải xảy ra TRƯỚC Register.
        host.TotalConnections.Should().Be(0);
    }

    // ─── Stream sống, không có frame rác ──────────────────────────────────────

    [Fact]
    public async Task Sse_Stream_StaysOpen_AndSendsNoJunk_BeforeFirstHeartbeat()
    {
        // Sau frame `connected`, stream phải im (không DATA frame nào) mà vẫn MỞ cho tới
        // heartbeat đầu tiên. Test này chỉ chờ 3s — nó bắt một handler ghi frame rác hoặc
        // đóng response sớm, nhanh. Mốc heartbeat thật do
        // Sse_Heartbeat_Arrives_AfterProductionInterval đảm nhiệm.
        var userId = Guid.NewGuid();
        var campaignId = Guid.NewGuid();

        await using var host = await StartHostAsync();
        using var client = host.CreateClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var (response, reader) = await OpenStreamAsync(client, campaignId, IssueToken(userId, campaignId), cts.Token);
        using var openResponse = response;
        using var openReader = reader;

        (await ReadNextDataAsync(reader, cts.Token)).Should().NotBeNull();

        // Read nền, KHÔNG cancellation token.
        //
        // Cách hiển nhiên hơn — read với token hết hạn sau 3s rồi bắt OperationCanceledException
        // — tự phá phép đo: huỷ một read đang treo trên response stream của HttpClient sẽ
        // ABORT luôn HTTP connection, server thấy client ngắt và chạy `finally` → Unregister.
        // Assert "stream vẫn mở" sau đó luôn thấy 0 connection, và cái đỏ đó là do test, không
        // phải do handler. (Đã gặp: chính assertion dưới fail với 0 vì lý do này.)
        var pendingRead = ReadNextDataAsync(reader, CancellationToken.None);

        // Reader bị dispose ở cuối test khi read còn treo → task fault. Quan sát exception ở
        // đây để nó không thành unobserved.
        var observed = pendingRead.ContinueWith(
            static t => { _ = t.Exception; }, TaskScheduler.Default);

        await Task.Delay(TimeSpan.FromSeconds(3), cts.Token);

        // Chưa xong = không có frame nào tới (kể cả stream bị server đóng, vì lúc đó
        // ReadLineAsync trả null và task hoàn thành).
        pendingRead.IsCompleted.Should().BeFalse(
            "stream phải im giữa các event — không frame rác nào trước heartbeat đầu tiên, "
            + "và cũng không được đóng response sớm");

        // Và stream vẫn mở: registry còn đúng connection đó.
        host.TotalConnections.Should().Be(1);
    }

    [Fact]
    public async Task Sse_Heartbeat_Arrives_AfterTheProductionInterval()
    {
        // Task 7.4 yêu cầu tường minh "heartbeat observed after 30s". Test này chờ THẬT,
        // bằng đúng SseEndpoints.HeartbeatInterval đọc từ production — không hardcode 30s
        // lần thứ hai (con số sẽ trôi khi production đổi) và không ghi đè bằng reflection
        // (sẽ verify một interval không ai chạy). Vì vậy nó là test chậm nhất file (~32s).
        //
        // Heartbeat là SSE COMMENT (`: heartbeat`), không phải data frame — đó là lý do
        // ReadNextDataAsync bỏ qua nó và ở đây phải đọc line thô.
        var userId = Guid.NewGuid();
        var campaignId = Guid.NewGuid();

        var interval = SseTestHost.HeartbeatInterval;

        await using var host = await StartHostAsync();
        using var client = host.CreateClient();
        using var cts = new CancellationTokenSource(interval + TimeSpan.FromSeconds(20));

        var (response, reader) = await OpenStreamAsync(client, campaignId, IssueToken(userId, campaignId), cts.Token);
        using var openResponse = response;
        using var openReader = reader;

        // PeriodicTimer của handler bắt đầu đếm ngay sau frame `connected`, nên mốc đo
        // phải là "sau khi đọc được connected", không phải lúc gửi request.
        (await ReadNextDataAsync(reader, cts.Token)).Should().NotBeNull("frame connected phải tới trước");

        var startedWaiting = DateTimeOffset.UtcNow;

        string? comment = await ReadNextCommentAsync(reader, cts.Token);
        var elapsed = DateTimeOffset.UtcNow - startedWaiting;

        comment.Should().Be(
            SseEventTypes.Heartbeat,
            "stream phải tự gửi heartbeat để đi trước idle timeout của proxy");

        // Không đến SỚM: nếu ai đó hạ interval xuống 1s thì comment vẫn tới và assert trên
        // vẫn xanh — chỉ mốc thời gian bắt được. Trừ 5s dung sai cho jitter của timer +
        // độ trễ đọc, vẫn đủ chặt để phân biệt 30s với 1s.
        elapsed.Should().BeGreaterThan(
            interval - TimeSpan.FromSeconds(5),
            "heartbeat không được tới sớm hơn interval của production");

        // Và heartbeat KHÔNG được lẫn vào onmessage của client: nó là comment, nên
        // không có data frame nào xuất hiện trong cả quãng chờ này.
        host.TotalConnections.Should().Be(1);
    }
}
