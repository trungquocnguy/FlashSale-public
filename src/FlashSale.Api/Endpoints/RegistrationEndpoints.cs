using System.Security.Claims;
using FlashSale.Application.Interfaces;
using FlashSale.Domain.Entities;

namespace FlashSale.Api.Endpoints;

/// <summary>
/// Pre-sale registration (PRD:614, HLD Diagram 3).
///
/// <para>
/// Đăng ký chỉ mua PRIORITY trong queue, không phải quyền mua. User không đăng ký vẫn
/// enqueue được ở normal priority — không có 403 ở đây và cũng không ở
/// <c>POST /queue</c> (design.md Decision 1).
/// </para>
/// </summary>
public static class RegistrationEndpoints
{
    private sealed class Marker;

    public static void MapRegistrationEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/campaigns/{campaignId:guid}/register", RegisterForCampaign)
            .WithTags("Registration")
            .WithName("RegisterForCampaign")
            .WithSummary("Register in advance for a campaign to get queue priority")
            .RequireAuthorization()
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status500InternalServerError);
    }

    private static async Task<IResult> RegisterForCampaign(
        Guid campaignId,
        ClaimsPrincipal user,
        ICampaignRepository campaignRepo,
        IRegistrationRepository registrationRepo,
        IWhitelistService whitelistService,
        ILogger<Marker> logger,
        CancellationToken cancellationToken)
    {
        string? userIdClaim = user.FindFirstValue(ClaimTypes.NameIdentifier)
                          ?? user.FindFirstValue("sub");

        if (string.IsNullOrEmpty(userIdClaim) || !Guid.TryParse(userIdClaim, out var userId))
        {
            return Results.BadRequest(new { status = "error", message = "Invalid user identity" });
        }

        var campaign = await campaignRepo.GetByIdAsync(campaignId);
        if (campaign is null)
        {
            return Results.NotFound(new { status = "error", message = "Campaign not found" });
        }

        bool alreadyRegistered = await registrationRepo.ExistsAsync(userId, campaignId, cancellationToken);

        if (!alreadyRegistered)
        {
            try
            {
                await registrationRepo.AddAsync(
                    Registration.Create(userId, campaignId), cancellationToken);
            }
            catch (Exception ex) when (IsDuplicateKeyException(ex))
            {
                // Race: hai request song song đều qua ExistsAsync trước khi ai kịp INSERT.
                // UNIQUE(user_id, campaign_id) bắt được → coi như đã đăng ký, không phải lỗi.
                // Register là idempotent (task 3.8), nên vẫn đi tiếp xuống SADD.
                logger.LogInformation(
                    "Concurrent duplicate registration absorbed — User {UserId}, Campaign {CampaignId}",
                    userId, campaignId);
                alreadyRegistered = true;
            }
        }

        // SADD sau khi DB đã có row. Set nên tự idempotent — gọi lại vô hại, và nó chữa
        // được trường hợp row DB có sẵn từ trước nhưng Redis đã mất key (evict/flush).
        //
        // KHÔNG swallow lỗi Redis ở đây: nếu SADD fail âm thầm, user thấy 200 nhưng
        // vĩnh viễn enqueue ở normal priority. Để exception nổi lên 500 để client retry.
        await whitelistService.AddAsync(campaignId, userId, cancellationToken);

        logger.LogInformation(
            "Registration processed — User {UserId}, Campaign {CampaignId}, AlreadyRegistered {AlreadyRegistered}",
            userId, campaignId, alreadyRegistered);

        // Cùng shape 200 cho cả lần đầu và lần lặp — idempotent (PRD:614).
        return Results.Ok(new
        {
            registered = true,
            eligibility = true,
            campaignId,
            alreadyRegistered
        });
    }

    private static bool IsDuplicateKeyException(Exception ex)
    {
        // Npgsql: PostgresException.SqlState = "23505" (unique_violation), thường bị bọc
        // trong DbUpdateException → phải đi hết chain. Match theo tên type để tầng Api
        // không phải reference Npgsql/EF (cùng cách OrderProcessingService đang làm).
        var current = ex;
        while (current != null)
        {
            if (current.GetType().Name == "PostgresException"
                && current.Message.Contains("23505"))
            {
                return true;
            }
            current = current.InnerException;
        }
        return false;
    }
}
