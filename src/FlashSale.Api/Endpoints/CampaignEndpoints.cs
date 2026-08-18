using System.Security.Claims;
using FlashSale.Application.DTOs;
using FlashSale.Application.Interfaces;
using FlashSale.Domain.Enums;

namespace FlashSale.Api.Endpoints;

public static class CampaignEndpoints
{
    private sealed class Marker;

    public static void MapCampaignEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/campaigns")
            .WithTags("Campaigns");

        // GET /api/campaigns/{campaignId}
        group.MapGet("/{campaignId:guid}", GetCampaign)
            .WithName("GetCampaign")
            .WithSummary("Get campaign details")
            .Produces<CampaignDto>()
            .Produces(StatusCodes.Status404NotFound);

        // POST /api/campaigns/{campaignId}/activate (admin)
        group.MapPost("/{campaignId:guid}/activate", ActivateCampaign)
            .WithName("ActivateCampaign")
            .WithSummary("Activate a campaign and initialize stock in Redis")
            .RequireAuthorization("AdminPolicy")
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> GetCampaign(
        Guid campaignId,
        ICampaignRepository campaignRepo)
    {
        var campaign = await campaignRepo.GetByIdAsync(campaignId);
        if (campaign is null)
        {
            return Results.NotFound(new { message = "Campaign not found" });
        }

        return Results.Ok(new CampaignDto(
        campaign.Id,
        campaign.Name,
        campaign.Status.ToString(),
        campaign.Price,
        campaign.InitialStock,
        campaign.MaxPerUser,
        campaign.StartsAt,
        campaign.EndsAt));
    }

    /// <summary>
    /// Bật campaign + nạp stock vào Redis (task 11.4b).
    ///
    /// <para>
    /// <b>Trước đây hàm này gọi <c>UpdateStatusAsync</c> trực tiếp</b>, bỏ qua
    /// <see cref="Domain.Entities.Campaign.Activate"/> và không ghi row
    /// <c>campaign_transitions</c> nào. Sau khi 11.2/11.3 vào, nó là đường DUY NHẤT còn đổi
    /// status mà không để lại dấu vết — tức là làm requirement "every transition is audited"
    /// (PRD P1-11) sai một cách âm thầm, đúng loại lỗi khó phát hiện nhất vì hệ thống vẫn chạy.
    /// </para>
    ///
    /// <para>
    /// <b>Giữ endpoint chứ không bỏ</b> (spec campaign-lifecycle:54 cho hai lựa chọn): nó làm
    /// thêm một việc mà <c>PATCH .../status</c> không làm — <c>InitializeStockAsync</c> ghi
    /// shard stock. Bỏ nó đi thì người vận hành phải nhớ gọi hai API đúng thứ tự, và quên bước
    /// hai sẽ tạo ra campaign ACTIVE với stock rỗng.
    /// </para>
    ///
    /// <para>
    /// <b>Thứ tự: stock TRƯỚC, status sau.</b> Nếu status commit trước mà nạp stock lỗi,
    /// campaign mở bán với zero stock và mọi người mua nhận sold-out sai. Ngược lại — stock có
    /// nhưng status còn SCHEDULED — chỉ là chưa mở bán, retry được, không ai thấy dữ liệu sai.
    /// </para>
    /// </summary>
    private static async Task<IResult> ActivateCampaign(
        Guid campaignId,
        ClaimsPrincipal user,
        ICampaignRepository campaignRepo,
        IStockService stockService,
        ILogger<Marker> logger,
        CancellationToken cancellationToken)
    {
        var campaign = await campaignRepo.GetByIdAsync(campaignId);
        if (campaign is null)
        {
            return Results.NotFound(new { message = "Campaign not found" });
        }

        // Guard bằng state machine thay vì tự liệt kê `!= Scheduled && != Ready`: danh sách
        // viết tay ở đây sẽ lệch khỏi Campaign.CanTransitionTo ngay lần ai đó thêm state.
        // Đáng chú ý là state machine cho PAUSED → ACTIVE, nên endpoint này giờ resume được
        // một campaign đang pause — điều mà điều kiện cũ chặn (PRD:211 emergency-pause phải
        // là cửa hai chiều).
        if (!campaign.CanTransitionTo(CampaignStatus.Active))
        {
            return Results.BadRequest(new { message = $"Cannot activate campaign in {campaign.Status} status" });
        }

        // Initialize stock in Redis. Hàm này cũng set `campaign:{id}:status = ACTIVE`
        // (RedisStockService.cs:48) nên không cần gọi SetCampaignStatusAsync lần nữa ở đây.
        await stockService.InitializeStockAsync(
        campaign.Id, campaign.InitialStock, campaign.ShardCount);

        // Update DB status + audit row trong cùng một transaction (PRD P1-11)
        string actor = AdminCampaignEndpoints.ResolveActor(user);
        var transition = campaign.Activate(actor, "Activated via POST /activate");
        await campaignRepo.ApplyTransitionAsync(campaign.Id, transition, cancellationToken);

        logger.LogInformation(
        "Campaign {CampaignId} activated with {Stock} stock across {Shards} shards by {Actor}",
        campaign.Id, campaign.InitialStock, campaign.ShardCount, actor);

        return Results.Ok(new { message = "Campaign activated", campaignId = campaign.Id });
    }
}
