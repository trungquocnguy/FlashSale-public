using FlashSale.Application.DTOs;
using FlashSale.Application.Interfaces;
using FlashSale.SseService.Services;

namespace FlashSale.SseService.Endpoints;

/// <summary>
/// SSE endpoint cho queue notifications — <c>GET /sse/queue/{campaignId}?token={queueToken}</c>.
///
/// <para>
/// <b>Endpoint là AllowAnonymous và tự validate token trong handler (design.md Decision 6).</b>
/// Đây là chỗ CỐ Ý lệch khỏi <c>Implementing.md:3990-4009</c>, vốn khai báo
/// <c>RequireAuthorization()</c> rồi đọc <c>ClaimTypes.NameIdentifier</c>/<c>sub</c>. Một
/// <c>queueToken</c> (<c>Implementing.md:4238-4300</c>) chỉ mang <c>qt_user</c>/<c>qt_campaign</c>/
/// <c>qt_enq</c> — không có <c>sub</c>, không có <c>nameidentifier</c>. Làm đúng theo manual thì
/// JwtBearer pipeline chấp nhận signature, nhưng <c>Guid.TryParse(claim)</c> trong handler luôn
/// fail → 401 vĩnh viễn ở MỌI lần reconnect, tức là feature reconnect (PRD P1-2) không bao giờ
/// chạy được. Nên: pipeline không authorise stream nữa, <see cref="IQueueTokenService.TryValidate"/>
/// làm việc đó.
/// </para>
///
/// <para>
/// Hook <c>OnMessageReceived</c> ở <c>Program.cs</c> vẫn để nguyên (vô hại: nó chỉ gán
/// <c>context.Token</c> cho scheme JwtBearer, mà route này không còn yêu cầu authorization).
/// </para>
///
/// <para>
/// <b>Ngoài scope:</b> sticky session. <see cref="ConnectionRegistry"/> là in-memory nên đúng
/// trên MỘT instance; chạy nhiều instance mà thiếu NGINX <c>ip_hash</c> sẽ cho client một stream
/// im lặng — xem "Known limitations" trong tasks.md.
/// </para>
/// </summary>
public static class SseEndpoints
{
    /// <summary>
    /// Chu kỳ heartbeat. 30s theo spec (<c>Implementing.md:4014-4040</c>) — đủ ngắn để đi trước
    /// idle timeout mặc định của proxy (NGINX <c>proxy_read_timeout</c> 60s).
    ///
    /// <para>
    /// Public để test 7.4 ĐỌC giá trị thật rồi chờ đúng bằng nó, thay vì hardcode 30s lần thứ
    /// hai hoặc ghi đè bằng reflection — cả hai cách đó đều cho một test xanh trên một con số
    /// không ai chạy trong production.
    /// </para>
    /// </summary>
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);

    private sealed class Marker;

    /// <summary>Đăng ký route <c>GET /sse/queue/{campaignId}</c>.</summary>
    public static void MapSseEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/sse/queue/{campaignId:guid}", StreamAsync)
            .WithTags("SSE")
            .WithName("StreamQueue")
            .WithSummary("Open a Server-Sent Events stream for a campaign queue")
            // AllowAnonymous CÓ CHỦ Ý — xem doc-comment của class. Token được validate
            // trong handler; RequireAuthorization() ở đây sẽ chặn mọi queueToken hợp lệ.
            .AllowAnonymous()
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized);
    }

    private static async Task StreamAsync(
        Guid campaignId,
        HttpContext context,
        IQueueTokenService queueTokenService,
        ConnectionRegistry registry,
        ILogger<Marker> logger,
        CancellationToken cancellationToken)
    {
        // ─── 1. Token ────────────────────────────────────────
        // EventSource của browser không cho set Authorization header → token đi qua query string.
        string? token = context.Request.Query["token"].FirstOrDefault();

        if (string.IsNullOrWhiteSpace(token))
        {
            await RejectAsync(context, logger, campaignId, "missing token", cancellationToken);
            return;
        }

        // TryValidate trả null cho MỌI lỗi (signature, hết hạn, thiếu claim, rác) — không throw.
        var claims = queueTokenService.TryValidate(token);

        if (claims is null)
        {
            await RejectAsync(context, logger, campaignId, "invalid or expired token", cancellationToken);
            return;
        }

        // Cross-check bắt buộc (design.md Decision 6): token phát cho campaign A không được
        // mở stream của campaign B. Thiếu bước này thì một token hợp lệ bất kỳ mở được mọi
        // campaign, và token mất tính "capability cho đúng một campaign".
        if (claims.CampaignId != campaignId)
        {
            await RejectAsync(
                context, logger, campaignId,
                $"token issued for campaign {claims.CampaignId}", cancellationToken);
            return;
        }

        var userId = claims.UserId;

        // ─── 2. SSE headers ──────────────────────────────────
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.Headers.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers.Connection = "keep-alive";
        context.Response.Headers["X-Accel-Buffering"] = "no"; // tắt buffering của NGINX

        await context.Response.Body.FlushAsync(cancellationToken);

        // ─── 3. Register + initial event ─────────────────────
        var connection = new SseConnection(context.Response.Body);
        registry.Register(userId, connection);

        logger.LogInformation(
            "SSE connection opened — User {UserId}, Campaign {CampaignId} (total: {Total})",
            userId, campaignId, registry.GetTotalConnections());

        try
        {
            // Event `connected` đi qua SseEnvelope — CÙNG shape với mọi event do
            // RedisSsePublisher phát ({timestamp, payload:{event,...}}), nên client chỉ cần
            // một parser. Frame này cũng là thứ chứng minh stream đã mở: header của
            // response chỉ được flush thật sự khi có body đầu tiên.
            await connection.WriteAsync(
                SseEnvelope.Serialize(new
                {
                    @event = SseEventTypes.Connected,
                    userId,
                    campaignId,
                    enqueuedAt = claims.EnqueuedAt
                }),
                cancellationToken);

            // ─── 4. Heartbeat ────────────────────────────────
            // SSE comment (`: heartbeat`) chứ không phải data frame: nó giữ connection sống
            // qua proxy mà không đẩy một event rác vào onmessage của client.
            using var heartbeatTimer = new PeriodicTimer(HeartbeatInterval);
            while (await heartbeatTimer.WaitForNextTickAsync(cancellationToken))
            {
                await connection.WriteCommentAsync(SseEventTypes.Heartbeat, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Client disconnect — đường ra bình thường của một SSE stream, không phải lỗi.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "SSE stream error — User {UserId}, Campaign {CampaignId}", userId, campaignId);
        }
        finally
        {
            // Unregister trong `finally`: mọi đường ra (disconnect, lỗi ghi, shutdown) đều
            // phải dọn entry, nếu không registry rò rỉ connection chết và BroadcastAsync
            // ghi vào stream đã đóng.
            registry.Unregister(userId, connection);
            logger.LogInformation(
                "SSE connection closed — User {UserId}, Campaign {CampaignId} (remaining: {Total})",
                userId, campaignId, registry.GetTotalConnections());
        }
    }

    /// <summary>
    /// 401 và KHÔNG mở stream. Không ghi <c>text/event-stream</c> ở đây: trả một stream rồi
    /// đóng ngay sẽ khiến <c>EventSource</c> của client tự reconnect vô hạn thay vì báo lỗi.
    /// </summary>
    private static async Task RejectAsync(
        HttpContext context,
        ILogger logger,
        Guid campaignId,
        string reason,
        CancellationToken cancellationToken)
    {
        logger.LogWarning(
            "SSE connection rejected — Campaign {CampaignId}, reason: {Reason}",
            campaignId, reason);

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.ContentType = "application/json";

        // Lý do trả về cố tình chung chung (không phân biệt thiếu token / sai signature /
        // hết hạn) — chi tiết nằm trong log phía server, không đưa cho caller ẩn danh.
        await context.Response.WriteAsync(
            """{"status":"unauthorized","message":"A valid queueToken is required for this campaign"}""",
            cancellationToken);
    }
}
