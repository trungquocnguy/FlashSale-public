using StackExchange.Redis;

namespace FlashSale.Api.Middleware;

public class CampaignStatusMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<CampaignStatusMiddleware> _logger;

    // RequestDelegate inject qua constructor — middleware là singleton
    public CampaignStatusMiddleware(RequestDelegate next, ILogger<CampaignStatusMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // Chỉ apply cho queue endpoint
        if (!context.Request.Path.StartsWithSegments("/api/campaigns"))
        {
            await _next(context);
            return;
        }

        // Extract campaignId từ route
        // Path pattern: /api/campaigns/{campaignId}/queue
        // Segments: [0]=api, [1]=campaigns, [2]=campaignId, [3]=queue
        string[]? pathSegments = context.Request.Path.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (pathSegments is not { Length: 4 }
            || pathSegments[0] != "api"
            || pathSegments[1] != "campaigns"
            || pathSegments[3] != "queue"
            || !Guid.TryParse(pathSegments[2], out var campaignId))
        {
            await _next(context);
            return;
        }

        // Check Redis cache trước — fast path
        var redis = context.RequestServices.GetRequiredService<IConnectionMultiplexer>();
        var db = redis.GetDatabase();

        try
        {
            string statusKey = $"campaign:{campaignId}:status";
            var cachedStatus = await db.StringGetAsync(statusKey);

            // Cache MISS → pass through (fail-open). Đây là quyết định có chủ đích, và nó
            // NGƯỢC với fail-closed của rate limiting (PRD DD-6) — vì hai bên bảo vệ hai thứ
            // khác nhau:
            //
            //   • Key này chỉ được ghi bởi InitializeStockAsync và SetCampaignStatusAsync.
            //     Một campaign activate từ trước lần deploy này, hoặc sau khi Redis mất dữ
            //     liệu, sẽ KHÔNG có key — dù nó đang ACTIVE hợp lệ trong DB.
            //   • Fail-closed ở đây sẽ biến một cache miss thành sập toàn bộ đợt bán.
            //   • Cái giá của fail-open lại nhỏ: OrderProcessingService.cs:45 kiểm tra
            //     `campaign.IsActive()` trên DB — nguồn sự thật — trước khi tạo order. Nên
            //     request lọt qua đây vẫn KHÔNG tạo được order cho campaign đang pause;
            //     thiệt hại là một message chạy không, không phải một đơn sai.
            //
            // Rate limiter không có lớp kiểm tra thứ hai như vậy, nên nó phải fail-closed.
            if (!cachedStatus.HasValue)
            {
                await _next(context);
                return;
            }

            // Toàn bộ tập status KHÔNG được nhận enqueue, không chỉ SOLD_OUT (task 11.9).
            // Middleware này là điểm chặn DUY NHẤT trước khi publish: EnqueueService không
            // kiểm tra status ở đâu cả. Bỏ sót một state ở đây nghĩa là message vẫn vào
            // broker rồi mới bị Worker loại — đúng thứ mà spec campaign-lifecycle:64 cấm
            // ("no ProcessOrderMessage is published").
            //
            // Dạng chuỗi khớp RedisStockService.ToCacheValue: SoldOut → "SOLD_OUT",
            // còn lại → tên enum in hoa.
            string status = cachedStatus.ToString();
            var rejection = status switch
            {
                // Kết thúc thật — không bao giờ mở lại, nên 410 Gone và client nên thôi thử.
                "SOLD_OUT" => (Code: StatusCodes.Status410Gone,
                               Status: "sold_out",
                               Message: "Campaign has ended — all stock sold"),
                "ENDED" => (Code: StatusCodes.Status410Gone,
                            Status: "ended",
                            Message: "Campaign has ended"),
                "CANCELLED" => (Code: StatusCodes.Status410Gone,
                                Status: "cancelled",
                                Message: "Campaign was cancelled"),

                // Tạm thời — 409 Conflict, không phải 410: PAUSED resume được về ACTIVE
                // (Campaign.CanTransitionTo), nên nói "Gone" với client là sai sự thật và
                // sẽ khiến nó bỏ luôn một campaign còn sống lại được.
                "PAUSED" => (Code: StatusCodes.Status409Conflict,
                             Status: "paused",
                             Message: "Campaign is temporarily paused"),

                // Chưa mở bán. Cả hai state này bình thường không có mặt trong cache
                // (InitializeStockAsync ghi ACTIVE ngay khi mở), nhưng nếu operator hạ
                // status qua PATCH thì phải chặn đúng chứ không lọt.
                "SCHEDULED" or "READY" => (Code: StatusCodes.Status409Conflict,
                                           Status: "not_started",
                                           Message: "Campaign has not started yet"),

                _ => default
            };

            if (rejection != default)
            {
                _logger.LogInformation(
                "Campaign {CampaignId} is {CampaignStatus} — early reject with {StatusCode}",
                campaignId, status, rejection.Code);

                context.Response.StatusCode = rejection.Code;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsJsonAsync(new
                {
                    status = rejection.Status,
                    message = rejection.Message
                });
                return;
            }
        }
        catch (RedisConnectionException ex)
        {
            // Redis down → pass through, let service handle
            _logger.LogWarning(ex, "Redis unavailable in CampaignStatusMiddleware — passing through");
        }

        await _next(context);
    }
}

// Extension method để register middleware
public static class CampaignStatusMiddlewareExtensions
{
    public static IApplicationBuilder UseCampaignStatusCheck(this IApplicationBuilder app) => app.UseMiddleware<CampaignStatusMiddleware>();
}
