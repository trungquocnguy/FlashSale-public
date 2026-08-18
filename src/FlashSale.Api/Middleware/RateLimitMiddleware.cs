using System.Security.Claims;
using FlashSale.Application.DTOs;
using FlashSale.Application.Interfaces;

namespace FlashSale.Api.Middleware;

/// <summary>
/// Ba tier sliding-window trước khi request chạm endpoint: global (per campaign) → per-IP → per-user
/// (PRD:252, :543-544).
///
/// <para>
/// Status code phụ thuộc vào NGUỒN của quyết định, không phải tier:
/// deny từ Redis → <c>429</c>; deny từ fallback in-memory (Redis đã lỗi) → <c>503</c>
/// (PRD:118, DD-6). Cả hai đường đều mang <c>Retry-After</c> tính từ phần còn lại thực của
/// window (task 11.5) — hằng số cứng là sai.
/// </para>
/// </summary>
public class RateLimitMiddleware(
    RequestDelegate next,
    ThrottlingOptions options,
    ILogger<RateLimitMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        // Tắt hoàn toàn khi cờ off (task 5.7) — không resolve limiter, không chạm Redis.
        if (!options.RateLimitEnabled
            || context.Request.Method != HttpMethods.Post
            || !TryExtractCampaignId(context.Request.Path.Value, out var campaignId))
        {
            await next(context);
            return;
        }

        var rateLimiter = context.RequestServices.GetRequiredService<IRateLimiter>();

        // Global trước: rẻ nhất và bảo vệ toàn hệ thống, nên chặn ở đây thì hai tier sau
        // khỏi phải chạy.
        var globalCheck = await rateLimiter.CheckGlobalLimitAsync(campaignId, context.RequestAborted);
        if (!globalCheck.Allowed)
        {
            logger.LogWarning("Campaign {CampaignId} hit the global rate limit", campaignId);
            await WriteThrottledResponseAsync(context, globalCheck);
            return;
        }

        // Per-IP. RemoteIpAddress null là bình thường dưới WebApplicationFactory (task 5.4):
        // bỏ QUA tier này, không NRE và cũng không bỏ qua các tier còn lại.
        string? ip = ResolveClientIp(context);
        if (ip is not null)
        {
            var ipCheck = await rateLimiter.CheckIpLimitAsync(ip, context.RequestAborted);
            if (!ipCheck.Allowed)
            {
                logger.LogWarning("IP {ClientIp} rate limited", ip);
                await WriteThrottledResponseAsync(context, ipCheck);
                return;
            }
        }
        else
        {
            logger.LogDebug("Client IP unresolved — skipping the per-IP rate limit tier");
        }

        // Per-user. Request chưa authenticate thì không có tier này; endpoint phía sau đã
        // RequireAuthorization nên nó sẽ tự trả 401.
        if (TryExtractUserId(context.User, out var userId))
        {
            var userCheck = await rateLimiter.CheckUserLimitAsync(userId, campaignId, context.RequestAborted);
            if (!userCheck.Allowed)
            {
                logger.LogWarning(
                    "User {UserId} rate limited on Campaign {CampaignId}", userId, campaignId);
                await WriteThrottledResponseAsync(context, userCheck);
                return;
            }
        }

        await next(context);
    }

    /// <summary>
    /// CHỈ khớp <c>/api/campaigns/{guid}/queue</c> — cùng pattern 4-segment mà
    /// <c>CampaignStatusMiddleware</c>/<c>IdempotencyMiddleware</c>/<c>QueueDepthMiddleware</c>
    /// dùng, có chủ đích.
    /// <para>
    /// PRD:543-544 đặt rate limit ở bước 3 của flow Giờ G — bảo vệ đường enqueue, không phải
    /// mọi POST dưới một campaign. Nới ra <c>/register</c> (group 3, trước giờ G) hay
    /// <c>/waitlist</c> (group 6, sau khi đã bị từ chối) sẽ áp một ngưỡng 3 req/10s không thuộc
    /// spec của flow đó lên hai flow khác — vừa sai phạm vi, vừa dễ tạo false positive không ai
    /// yêu cầu.
    /// </para>
    /// </summary>
    private static bool TryExtractCampaignId(string? path, out Guid campaignId)
    {
        campaignId = Guid.Empty;

        string[]? segments = path?.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments is { Length: 4 }
            && segments[0] == "api"
            && segments[1] == "campaigns"
            && segments[3] == "queue"
            && Guid.TryParse(segments[2], out campaignId);
    }

    private static bool TryExtractUserId(ClaimsPrincipal user, out Guid userId)
    {
        string? claim = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub");
        return Guid.TryParse(claim, out userId);
    }

    /// <summary>
    /// null nghĩa là KHÔNG xác định được IP → caller bỏ qua tier per-IP.
    /// <para>
    /// Không rơi về chuỗi <c>"unknown"</c> như bản trong manual: mọi request không có IP sẽ
    /// dùng chung một key, nên dưới <c>WebApplicationFactory</c> (RemoteIpAddress luôn null)
    /// 20 request bất kỳ là đủ khoá cả test suite bằng một tier đáng lẽ không áp dụng được.
    /// </para>
    /// <para>
    /// <c>X-Forwarded-For</c> chỉ đáng tin sau reverse proxy (NGINX, Phase 3a) — client tự set
    /// header này thì tier per-IP thành vô nghĩa. Vẫn đọc vì deployment đích có proxy, nhưng
    /// yêu cầu là một IP parse được, không nhận chuỗi tuỳ ý.
    /// </para>
    /// </summary>
    private static string? ResolveClientIp(HttpContext context)
    {
        string? forwarded = context.Request.Headers["X-Forwarded-For"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(forwarded))
        {
            string first = forwarded.Split(',')[0].Trim();
            if (System.Net.IPAddress.TryParse(first, out var forwardedIp))
            {
                return forwardedIp.ToString();
            }
        }

        return context.Connection.RemoteIpAddress?.ToString();
    }

    /// <summary>
    /// 429 khi limiter Redis deny; 503 khi quyết định đến từ fallback in-memory (Redis lỗi,
    /// PRD DD-6). Cả hai luôn có <c>Retry-After</c> (task 11.5).
    /// </summary>
    private static async Task WriteThrottledResponseAsync(HttpContext context, RateLimitResult result)
    {
        context.Response.StatusCode = result.Degraded
            ? StatusCodes.Status503ServiceUnavailable
            : StatusCodes.Status429TooManyRequests;

        context.Response.ContentType = "application/json";

        // Retry-After là số giây nguyên (RFC 9110 §10.2.3). Ceiling thay vì truncate: window
        // còn 1.2s mà trả "1" thì client retry lúc vẫn còn bị chặn. Sàn 1 vì "0" là vô nghĩa.
        var retryAfter = result.RetryAfter ?? TimeSpan.FromSeconds(1);
        int retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
        context.Response.Headers.RetryAfter = retryAfterSeconds.ToString();

        await context.Response.WriteAsJsonAsync(new
        {
            status = result.Degraded ? "degraded_rate_limited" : "rate_limited",
            message = result.Reason ?? "Too many requests",
            retryAfterSeconds
        });
    }
}

public static class RateLimitMiddlewareExtensions
{
    public static IApplicationBuilder UseRateLimit(this IApplicationBuilder app)
        => app.UseMiddleware<RateLimitMiddleware>();
}
