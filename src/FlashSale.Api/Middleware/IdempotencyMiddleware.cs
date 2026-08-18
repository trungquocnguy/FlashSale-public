using System.Security.Claims;
using FlashSale.Application.Interfaces;
using StackExchange.Redis;

namespace FlashSale.Api.Middleware;

public class IdempotencyMiddleware(RequestDelegate next,
    ILogger<IdempotencyMiddleware> logger)
{

    public async Task InvokeAsync(HttpContext context)
    {
        // Chỉ apply cho POST /api/campaigns/{id}/queue
        if (context.Request.Method != HttpMethods.Post)
        {
            await next(context);
            return;
        }

        // Path pattern: /api/campaigns/{campaignId}/queue
        // Segments: [0]=api, [1]=campaigns, [2]=campaignId, [3]=queue
        string[]? pathSegments = context.Request.Path.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (pathSegments is not { Length: 4 } ||
            pathSegments[0] != "api" ||
            pathSegments[1] != "campaigns" ||
            pathSegments[3] != "queue" ||
            !Guid.TryParse(pathSegments[2], out var campaignId))
        {
            await next(context);
            return;
        }

        // Extract userId từ JWT
        string? userIdClaim = context.User.FindFirstValue(ClaimTypes.NameIdentifier)
                          ?? context.User.FindFirstValue("sub");

        if (string.IsNullOrEmpty(userIdClaim) || !Guid.TryParse(userIdClaim, out var userId))
        {
            await next(context);
            return;
        }

        var idempotencyService = context.RequestServices.GetRequiredService<IIdempotencyService>();
        bool lockAcquired = false;

        try
        {
            lockAcquired = await idempotencyService.TryAcquireLockAsync(
                campaignId, userId, TimeSpan.FromSeconds(30));

            if (!lockAcquired)
            {
                logger.LogInformation(
                    "Duplicate request blocked for User {UserId} Campaign {CampaignId}",
                    userId, campaignId);

                // Lấy ticket/position đã cấp lần đầu (task 11.10)
                long? ticket = await idempotencyService.GetTicketAsync(campaignId, userId);
                long? position = null;

                if (ticket.HasValue)
                {
                    var positionService = context.RequestServices.GetRequiredService<IQueuePositionService>();
                    long? done = await positionService.GetDepthAsync(campaignId);

                    // GetDepthAsync trả seq - done, nhưng ta cần position = ticket - done.
                    // Đọc done một cách riêng — best-effort như mọi counter read.
                    // Nếu Redis lỗi thì trả duplicate response không có position (vẫn hợp spec).
                    if (done.HasValue)
                    {
                        // done từ GetDepthAsync thật ra là depth, phải tính lại
                        // Thôi đọc trực tiếp done key
                        var db = context.RequestServices.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
                        var doneValue = await db.StringGetAsync($"queue:done:{campaignId}");
                        if (doneValue.HasValue && long.TryParse(doneValue, out long doneCount))
                        {
                            position = Math.Max(1, ticket.Value - doneCount);
                        }
                    }
                }

                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = "application/json";

                var response = new { status = "duplicate", message = "Request already being processed" };
                if (position.HasValue)
                {
                    await context.Response.WriteAsJsonAsync(new
                    {
                        response.status,
                        response.message,
                        position = position.Value
                    });
                }
                else
                {
                    await context.Response.WriteAsJsonAsync(response);
                }

                return;
            }
        }
        catch (Exception ex)
        {
            // Redis down → pass through (Phase 1a chấp nhận risk)
            logger.LogWarning(ex, "Idempotency check failed — passing through");
        }

        try
        {
            await next(context);

            // Release lock nếu request không tạo order thành công (sold_out, rejected, error...)
            // Giữ lock khi status = 200 OK với "reserved" → ngăn duplicate thực sự
            if (lockAcquired && context.Response.StatusCode != StatusCodes.Status200OK)
            {
                await idempotencyService.ReleaseLockAsync(campaignId, userId);
            }
        }
        catch
        {
            // Request failed → release lock để user có thể retry
            if (lockAcquired)
            {
                try
                {
                    await idempotencyService.ReleaseLockAsync(campaignId, userId);
                }
                catch (Exception releaseEx)
                {
                    logger.LogWarning(releaseEx,
                        "Failed to release idempotency lock after error — User {UserId}, Campaign {CampaignId}. Lock will expire via TTL.",
                        userId, campaignId);
                }
            }
            throw;
        }
    }
}

public static class IdempotencyMiddlewareExtensions
{
    public static IApplicationBuilder UseIdempotencyCheck(this IApplicationBuilder app) => app.UseMiddleware<IdempotencyMiddleware>();
}
