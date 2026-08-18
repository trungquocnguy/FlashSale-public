using FlashSale.Application.Interfaces;

namespace FlashSale.Api.Middleware;

/// <summary>
/// Load shedding theo độ sâu queue (PRD:253, :548-549). Đọc depth từ ticket counter
/// (<see cref="IQueuePositionService.GetDepthAsync"/> — <c>seq − done</c>, task 2.7),
/// KHÔNG dùng <c>LLEN queue:{campaignId}</c>: không có code nào ghi Redis list đó, message
/// nằm trong RabbitMQ, đọc key rỗng sẽ khiến guard này không bao giờ kích hoạt.
///
/// <para>
/// Ngưỡng: <c>stock × 2</c> bình thường, thắt lại <c>stock × 1.2</c> khi stock còn lại
/// dưới 10% <c>InitialStock</c>.
/// </para>
///
/// <para>
/// <b>Fail-open có chủ đích, ngược với rate limiter.</b> <see cref="IQueuePositionService"/>
/// trả <c>null</c> khi Redis lỗi — lúc đó KHÔNG shed, vì không đo được depth thì không có
/// cơ sở để reject traffic hợp lệ. Đây khác hướng với rate limiter (fail closed, PRD DD-6)
/// một cách có chủ đích: rate limiter bảo vệ chống bot flood nên thà chặn nhầm; depth guard
/// bảo vệ chống nghẽn cổ chai nên thà cho qua nhầm khi không chắc — đừng "thống nhất" hai
/// hành vi này.
/// </para>
/// </summary>
public class QueueDepthMiddleware(
    RequestDelegate next,
    ThrottlingOptions options,
    ILogger<QueueDepthMiddleware> logger)
{
    // Ngưỡng "sắp hết hàng" theo PRD:548-549 — dưới mức này threshold thắt từ ×2 xuống ×1.2.
    private const double LowStockFraction = 0.1;
    private const double NormalMultiplier = 2.0;
    private const double LowStockMultiplier = 1.2;

    public async Task InvokeAsync(HttpContext context)
    {
        if (!options.QueueDepthEnabled
            || context.Request.Method != HttpMethods.Post
            || !TryExtractCampaignId(context.Request.Path.Value, out var campaignId))
        {
            await next(context);
            return;
        }

        var campaignRepository = context.RequestServices.GetRequiredService<ICampaignRepository>();
        var campaign = await campaignRepository.GetByIdAsync(campaignId);
        if (campaign is null)
        {
            // Campaign không tồn tại — để endpoint phía sau trả 404 đúng ngữ nghĩa của nó.
            await next(context);
            return;
        }

        var queuePositionService = context.RequestServices.GetRequiredService<IQueuePositionService>();
        long? depth = await queuePositionService.GetDepthAsync(campaignId, context.RequestAborted);
        if (depth is null)
        {
            logger.LogWarning(
                "Queue depth unavailable for Campaign {CampaignId} (Redis lỗi) — fail-open, không shed",
                campaignId);
            await next(context);
            return;
        }

        var stockService = context.RequestServices.GetRequiredService<IStockService>();
        long remainingStock = await stockService.GetTotalStockAsync(campaignId, campaign.ShardCount);

        bool isLowStock = campaign.InitialStock > 0
            && remainingStock < campaign.InitialStock * LowStockFraction;
        double multiplier = isLowStock ? LowStockMultiplier : NormalMultiplier;
        long threshold = (long)(remainingStock * multiplier);

        if (depth.Value > threshold)
        {
            logger.LogWarning(
                "Queue depth {Depth} > threshold {Threshold} (stock {Stock}, low-stock {IsLowStock}) — Campaign {CampaignId}, shedding",
                depth, threshold, remainingStock, isLowStock, campaignId);

            await WriteShedResponseAsync(context, depth.Value, threshold);
            return;
        }

        await next(context);
    }

    /// <summary>
    /// CHỈ khớp <c>/api/campaigns/{guid}/queue</c> — hẹp hơn rate limiter một cách có chủ đích.
    /// <para>
    /// Depth guard bảo vệ đường vào hàng chờ (PRD:548-549). Nếu nới ra mọi POST dưới
    /// <c>/api/campaigns</c> thì <c>/register</c> (hành động TRƯỚC giờ G) và <c>/waitlist</c>
    /// (hành động của user ĐÃ bị từ chối) cũng bị shed theo độ sâu queue — cả hai đều không
    /// làm queue dài thêm, nên chặn chúng chỉ làm mất người dùng mà không giảm tải.
    /// Cùng pattern 4 segment mà <c>CampaignStatusMiddleware</c>/<c>IdempotencyMiddleware</c> dùng.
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

    /// <summary>
    /// 503 cố định + Retry-After ngắn (task 11.5) — không có "window còn lại" thực để đo như
    /// rate limiter, vì depth không giảm theo một mốc thời gian cố định mà theo tốc độ Worker
    /// xử lý xong message. Một giá trị nhỏ, cố định khuyến khích client backoff và thử lại
    /// sớm mà không tạo thêm áp lực ngay lập tức.
    /// </summary>
    private static async Task WriteShedResponseAsync(HttpContext context, long depth, long threshold)
    {
        const int retryAfterSeconds = 5;

        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.ContentType = "application/json";
        context.Response.Headers.RetryAfter = retryAfterSeconds.ToString();

        await context.Response.WriteAsJsonAsync(new
        {
            status = "queue_full",
            message = "Queue đang quá tải, vui lòng thử lại sau",
            depth,
            threshold,
            retryAfterSeconds
        });
    }
}

public static class QueueDepthMiddlewareExtensions
{
    public static IApplicationBuilder UseQueueDepthGuard(this IApplicationBuilder app)
        => app.UseMiddleware<QueueDepthMiddleware>();
}
