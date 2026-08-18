using System.Diagnostics;
using FlashSale.Application.Telemetry;

namespace FlashSale.Api.Middleware;

/// <summary>
/// Middleware đo request duration và emit histogram flashsale_request_duration (task 12.4).
///
/// <para>
/// Labels: route (endpoint pattern, VD "/api/campaigns/{id}"), status (HTTP status code).
/// Cardinality: số route * số status code — ổn định vì route là hữu hạn và status code
/// giới hạn trong [200, 599].
/// </para>
///
/// <para>
/// Đặt SAU UseRouting() để có endpoint metadata, TRƯỚC các middleware nghiệp vụ để đo
/// toàn bộ pipeline.
/// </para>
/// </summary>
public class RequestMetricsMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var sw = Stopwatch.StartNew();

        try
        {
            await next(context);
        }
        finally
        {
            sw.Stop();

            // Route pattern từ endpoint metadata. Fallback "unmatched" (KHÔNG dùng path thật)
            // để tránh cardinality explosion khi có 404/middleware reject sớm.
            var route = context.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.RouteEndpoint>()?.RoutePattern.RawText
                ?? "unmatched";

            var status = context.Response.StatusCode.ToString();

            FlashSaleMetrics.RequestDuration.Record(
                sw.Elapsed.TotalSeconds,
                new KeyValuePair<string, object?>(FlashSaleMetrics.RouteLabel, route),
                new KeyValuePair<string, object?>(FlashSaleMetrics.StatusLabel, status));
        }
    }
}

public static class RequestMetricsMiddlewareExtensions
{
    public static IApplicationBuilder UseRequestMetrics(this IApplicationBuilder app)
        => app.UseMiddleware<RequestMetricsMiddleware>();
}
