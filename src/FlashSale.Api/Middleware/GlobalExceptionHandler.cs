using System.Net;
using FlashSale.Application.Telemetry;
using FlashSale.Domain.Exceptions;

namespace FlashSale.Api.Middleware;

public class GlobalExceptionHandler(RequestDelegate next,
    ILogger<GlobalExceptionHandler> logger)
{
    /// <summary>
    /// Retry-After (giây) cho 503 khi Redis mất kết nối. Đặt bằng
    /// <c>QueueDepthMiddleware</c>'s fixed 5s (task 5.5) cho nhất quán giữa hai
    /// lý do 503 khác nhau của cùng một Api — client không cần biết phân biệt.
    /// </summary>
    private const int RedisDownRetryAfterSeconds = 5;

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (DomainException ex)
        {
            logger.LogWarning(ex, "Domain exception: {Message}", ex.Message);

            FlashSaleMetrics.ErrorRate.Add(1,
                new KeyValuePair<string, object?>(FlashSaleMetrics.KindLabel, "domain"));

            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsJsonAsync(new
            {
                status = "error",
                message = ex.Message
            });
        }
        catch (StackExchange.Redis.RedisConnectionException ex)
        {
            logger.LogError(ex, "Redis connection lost");

            FlashSaleMetrics.ErrorRate.Add(1,
                new KeyValuePair<string, object?>(FlashSaleMetrics.KindLabel, "redis"));

            context.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
            context.Response.ContentType = "application/json";

            // Retry-After trên MỌI 503, kể cả đường Redis-down này (PRD:279/:658, task 11.5).
            // Trước đây chỗ này trả 503 trần: client không có tín hiệu nào để chờ, nên nó
            // retry ngay — thêm tải lên đúng lúc hạ tầng đang yếu.
            //
            // Giá trị cố định ở đây là có lý do, khác với 429 của rate limiter (dùng cửa sổ
            // còn lại thật): Redis đã mất kết nối nên KHÔNG có cửa sổ nào đọc được, và mọi
            // ước lượng "bao giờ Redis sống lại" đều là bịa. RedisDownRetryAfterSeconds là
            // một khoảng lùi khiêm tốn, không phải một lời hứa về thời điểm hồi phục.
            context.Response.Headers.RetryAfter = RedisDownRetryAfterSeconds.ToString();

            await context.Response.WriteAsJsonAsync(new
            {
                status = "error",
                message = "Service temporarily unavailable. Please try again."
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
            "Unhandled exception — Path {Path}, Method {Method}",
            context.Request.Path, context.Request.Method);

            FlashSaleMetrics.ErrorRate.Add(1,
                new KeyValuePair<string, object?>(FlashSaleMetrics.KindLabel, "unhandled"));

            context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsJsonAsync(new
            {
                status = "error",
                message = "An unexpected error occurred"
            });
        }
    }
}

public static class GlobalExceptionHandlerExtensions
{
    public static IApplicationBuilder UseGlobalExceptionHandler(this IApplicationBuilder app) => app.UseMiddleware<GlobalExceptionHandler>();
}
