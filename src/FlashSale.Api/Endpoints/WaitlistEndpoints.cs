using System.Security.Claims;
using FlashSale.Application.Interfaces;
using FlashSale.Application.Services;

namespace FlashSale.Api.Endpoints;

/// <summary>
/// Waitlist opt-in (PRD:635, <c>Phase-2_Manual.md:991-994</c>).
///
/// <para>
/// User gọi endpoint này khi đã bị từ chối (sold out / queue full) và muốn được gọi lại
/// nếu có ai đó bỏ đơn. Idempotent theo (userId, campaignId): gọi lại KHÔNG tạo entry thứ
/// hai và trả về đúng vị trí hiện tại.
/// </para>
///
/// <para>
/// KHÔNG bị rate limit và KHÔNG bị queue-depth shedding: cả hai middleware chỉ khớp
/// <c>/api/campaigns/{guid}/queue</c> (quyết định của group 5 — xem
/// <c>RateLimitMiddleware</c>/<c>QueueDepthMiddleware</c>). Đúng như vậy: opt-in vào waitlist
/// không làm hàng chờ dài thêm, chặn nó chỉ làm mất người dùng mà không giảm tải.
/// </para>
/// </summary>
public static class WaitlistEndpoints
{
    private sealed class Marker;

    public static void MapWaitlistEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/campaigns/{campaignId:guid}/waitlist", JoinWaitlist)
            .WithTags("Waitlist")
            .WithName("JoinWaitlist")
            .WithSummary("Opt in to a campaign waitlist when sold out or queue full")
            .RequireAuthorization()
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status500InternalServerError);
    }

    private static async Task<IResult> JoinWaitlist(
        Guid campaignId,
        ClaimsPrincipal user,
        ICampaignRepository campaignRepo,
        WaitlistService waitlistService,
        ILogger<Marker> logger,
        CancellationToken cancellationToken)
    {
        string? userIdClaim = user.FindFirstValue(ClaimTypes.NameIdentifier)
                          ?? user.FindFirstValue("sub");

        if (string.IsNullOrEmpty(userIdClaim) || !Guid.TryParse(userIdClaim, out var userId))
        {
            return Results.BadRequest(new { status = "error", message = "Invalid user identity" });
        }

        // 404 trước khi INSERT: waitlist.campaign_id có FK sang campaigns, nên campaign không
        // tồn tại sẽ thành 500 từ tầng DB thay vì 404 đúng ngữ nghĩa. Cùng cách
        // RegistrationEndpoints đang làm.
        var campaign = await campaignRepo.GetByIdAsync(campaignId);
        if (campaign is null)
        {
            return Results.NotFound(new { status = "error", message = "Campaign not found" });
        }

        int position = await waitlistService.EnrollAsync(userId, campaignId, cancellationToken);

        logger.LogInformation(
            "Waitlist opt-in processed — User {UserId}, Campaign {CampaignId}, Position {Position}",
            userId, campaignId, position);

        // Cùng shape 200 cho lần đầu và lần lặp — idempotent (spec waitlist-management).
        return Results.Ok(new { waitlisted = true, position });
    }
}
