using System.Security.Claims;
using FlashSale.Application.Interfaces;
using FlashSale.Domain.Enums;

namespace FlashSale.Api.Endpoints;

/// <summary>
/// Đổi trạng thái campaign cho người vận hành: <c>PATCH /api/admin/campaigns/{id}/status</c>
/// (PRD:637-643, task 11.4).
///
/// <para>
/// Lý do endpoint này tồn tại là câu chuyện emergency-pause ở PRD:211 — on-call phải dừng được
/// một campaign đang chạy mà KHÔNG cần mở console database. Vì thế nó nhận mọi transition mà
/// state machine cho phép, chứ không chỉ pause.
/// </para>
///
/// <para>
/// <b>Hai endpoint admin khác bị hoãn sang Phase 3 một cách tường minh</b> (design.md
/// § Deferred scope): <c>POST /api/admin/campaigns</c> (milestone này campaign vẫn tạo bằng
/// seed SQL) và <c>GET .../report</c> (PRD P2-5). Đừng thêm chúng vào đây.
/// </para>
///
/// <para>
/// <b>Vì sao đi qua <see cref="Domain.Entities.Campaign.TransitionTo"/> +
/// <c>ICampaignRepository.ApplyTransitionAsync</c> chứ không phải <c>UpdateStatusAsync</c>.</b>
/// PRD P1-11 đòi mỗi lần đổi status phải có một row <c>campaign_transitions</c> ghi
/// ai/khi nào/vì sao, và row đó phải cùng transaction với status. <c>ApplyTransitionAsync</c>
/// (task 2.6) đã làm đúng việc đó; thêm một đường ghi audit thứ hai ở tầng endpoint sẽ tạo ra
/// hai nơi cùng chịu trách nhiệm cho một bất biến.
/// </para>
/// </summary>
public static class AdminCampaignEndpoints
{
    private sealed class Marker;

    /// <summary>
    /// Tiền tố actor cho transition do NGƯỜI kích hoạt, đặt cạnh
    /// <c>Campaign.SystemActor</c> ("system") và <c>WaitlistService</c> ("waitlist:drained").
    /// PRD P1-11 phân biệt hai loại: đọc <c>triggered_by</c> phải biết ngay đây là người hay
    /// máy, nên danh tính operator được ghi kèm tiền tố thay vì để trần một GUID.
    /// </summary>
    public const string OperatorActorPrefix = "admin:";

    public static void MapAdminCampaignEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPatch("/api/admin/campaigns/{campaignId:guid}/status", UpdateCampaignStatus)
            .WithTags("Admin")
            .WithName("UpdateCampaignStatus")
            .WithSummary("Change a campaign's status (emergency pause, resume, cancel, end)")
            .RequireAuthorization("AdminPolicy")
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> UpdateCampaignStatus(
        Guid campaignId,
        UpdateCampaignStatusRequest request,
        ClaimsPrincipal user,
        ICampaignRepository campaignRepo,
        IStockService stockService,
        ILogger<Marker> logger,
        CancellationToken cancellationToken)
    {
        // Reason PHẢI có và không được rỗng (spec campaign-lifecycle § "Missing reason" → 400).
        // Audit row không có lý do thì trả lời được "ai" và "khi nào" nhưng mất "vì sao" — tức
        // hụt đúng một phần ba yêu cầu P1-11, và là phần duy nhất máy không tự sinh lại được.
        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return Results.BadRequest(new
            {
                status = "error",
                message = "A non-empty reason is required so the audit row states why"
            });
        }

        if (!TryParseStatus(request.Status, out var targetStatus))
        {
            return Results.BadRequest(new
            {
                status = "error",
                message = $"Unknown target status '{request.Status}'. Valid: "
                          + string.Join(", ", Enum.GetNames<CampaignStatus>())
            });
        }

        var campaign = await campaignRepo.GetByIdAsync(campaignId);
        if (campaign is null)
        {
            return Results.NotFound(new { status = "error", message = "Campaign not found" });
        }

        // 409 TRƯỚC khi gọi TransitionTo, không phải catch DomainException sau đó:
        // GlobalExceptionHandler map DomainException → 400, nên để nó nổi lên sẽ trả 400 ở
        // chỗ spec đòi 409. Guard tường minh giữ status code là quyết định của endpoint này.
        if (!campaign.CanTransitionTo(targetStatus))
        {
            logger.LogWarning(
                "Rejected campaign {CampaignId} transition {From} → {To} (not allowed by the state machine)",
                campaignId, campaign.Status, targetStatus);

            return Results.Conflict(new
            {
                status = "error",
                message = $"Cannot transition campaign from {campaign.Status} to {targetStatus}",
                currentStatus = campaign.Status.ToString(),
                requestedStatus = targetStatus.ToString()
            });
        }

        string actor = ResolveActor(user);
        var fromStatus = campaign.Status;

        var transition = campaign.TransitionTo(targetStatus, actor, request.Reason);
        await campaignRepo.ApplyTransitionAsync(campaignId, transition, cancellationToken);

        // Cache SAU khi DB commit, cùng thứ tự WaitlistService.MaybeEndCampaignAsync dùng:
        // DB là nguồn sự thật, `campaign:{id}:status` chỉ là bản đọc nhanh cho
        // CampaignStatusMiddleware. Set cache trước rồi DB fail sẽ chặn người mua khỏi một
        // campaign mà database vẫn coi là đang chạy.
        //
        // Đây cũng chính là thứ làm PAUSE có hiệu lực thật (task 11.9): middleware đọc key này.
        await stockService.SetCampaignStatusAsync(campaignId, targetStatus, cancellationToken);

        logger.LogInformation(
            "Campaign {CampaignId} status changed {From} → {To} by {Actor} — {Reason}",
            campaignId, fromStatus, targetStatus, actor, request.Reason);

        return Results.Ok(new
        {
            campaignId,
            fromStatus = fromStatus.ToString(),
            status = targetStatus.ToString(),
            triggeredBy = actor,
            reason = request.Reason
        });
    }

    /// <summary>
    /// Nhận cả dạng PRD viết (<c>SOLD_OUT</c>, UPPER_SNAKE_CASE — cùng dạng
    /// <c>campaign:{id}:status</c> lưu trong Redis) và dạng tên enum (<c>SoldOut</c>).
    ///
    /// <para>
    /// Bỏ dấu <c>_</c> trước khi <c>Enum.TryParse(ignoreCase)</c>: không có bước đó thì
    /// <c>SOLD_OUT</c> — đúng chuỗi mà PRD và cache dùng — không parse được, và operator sẽ
    /// nhận 400 cho một giá trị hợp lệ theo tài liệu.
    /// </para>
    /// </summary>
    private static bool TryParseStatus(string? raw, out CampaignStatus status)
    {
        status = default;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        return Enum.TryParse(raw.Replace("_", string.Empty), ignoreCase: true, out status)
            && Enum.IsDefined(status);
    }

    /// <summary>
    /// Danh tính operator cho <c>triggered_by</c>. Ưu tiên <c>sub</c>/<c>nameidentifier</c>;
    /// rơi về <c>name</c> rồi tới <c>unknown</c> — nhưng KHÔNG bao giờ trả chuỗi rỗng, vì
    /// <c>Campaign.TransitionTo</c> throw trên actor rỗng và một 500 ở đây sẽ che mất
    /// nguyên nhân thật (JWT thiếu claim danh tính).
    ///
    /// <para>
    /// <c>internal</c> vì <c>CampaignEndpoints.ActivateCampaign</c> (task 11.4b) dùng lại nó:
    /// hai endpoint cùng ghi <c>triggered_by</c> nên phải sinh cùng một dạng chuỗi, nếu không
    /// truy vấn audit theo actor sẽ bỏ sót một nửa các transition do người thực hiện.
    /// </para>
    /// </summary>
    internal static string ResolveActor(ClaimsPrincipal user)
    {
        string? identity = user.FindFirstValue(ClaimTypes.NameIdentifier)
                           ?? user.FindFirstValue("sub")
                           ?? user.FindFirstValue(ClaimTypes.Name);

        return OperatorActorPrefix + (string.IsNullOrWhiteSpace(identity) ? "unknown" : identity);
    }

    /// <param name="Status">
    /// Status đích. Chấp nhận <c>PAUSED</c> hoặc <c>Paused</c> — xem <c>TryParseStatus</c>.
    /// </param>
    /// <param name="Reason">
    /// Bắt buộc, không rỗng — nó là cột <c>reason</c> của audit row (PRD P1-11).
    /// </param>
    public sealed record UpdateCampaignStatusRequest(string? Status, string? Reason);
}
