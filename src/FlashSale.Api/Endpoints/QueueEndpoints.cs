using System.Security.Claims;
using FlashSale.Application.Services;
using FlashSale.Application.Validators;
using FluentValidation;

namespace FlashSale.Api.Endpoints;

public static class QueueEndpoints
{
    private sealed class Marker;

    public static void MapQueueEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/campaigns/{campaignId:guid}/queue", ProcessQueueRequest)
            .WithTags("Queue")
            .WithName("QueueRequest")
            .WithSummary("Submit a purchase request to the flash sale queue")
            .RequireAuthorization()
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status410Gone)
            .Produces(StatusCodes.Status500InternalServerError);
    }

    private static async Task<IResult> ProcessQueueRequest(
        Guid campaignId,
        ClaimsPrincipal user,
        EnqueueService enqueueService,
        IValidator<QueueRequest> validator,
        ILogger<Marker> logger,
        CancellationToken cancellationToken)
    {
        // Minimal API không auto-validate như MVC — phải gọi tường minh, nếu không
        // QueueRequestValidator chỉ là code chết (task 3.7).
        // campaignId lấy từ route: constraint :guid đã chặn chuỗi không parse được,
        // nhưng Guid.Empty vẫn lọt qua constraint — validator chặn nốt.
        var validation = await validator.ValidateAsync(new QueueRequest(campaignId), cancellationToken);
        if (!validation.IsValid)
        {
            return Results.BadRequest(new
            {
                status = "error",
                message = string.Join("; ", validation.Errors.Select(e => e.ErrorMessage))
            });
        }

        // Extract userId từ JWT
        string? userIdClaim = user.FindFirstValue(ClaimTypes.NameIdentifier)
                          ?? user.FindFirstValue("sub");

        if (string.IsNullOrEmpty(userIdClaim) || !Guid.TryParse(userIdClaim, out var userId))
        {
            return Results.BadRequest(new { status = "error", message = "Invalid user identity" });
        }

        logger.LogInformation(
            "Queue request received — User {UserId}, Campaign {CampaignId}",
            userId, campaignId);

        var result = await enqueueService.EnqueueAsync(userId, campaignId, cancellationToken);

        // Phase 1b: API chỉ trả "queued" sau khi publish thành công.
        // Mọi response khác (sold_out, rejected, etc.) sẽ được quyết định ở Worker
        // và gửi về client qua SSE (Phase 2) hoặc qua polling endpoint (tạm Phase 1b).
        return Results.Ok(result);
    }
}
