using System.Diagnostics;
using Serilog;
using Serilog.Configuration;
using Serilog.Core;
using Serilog.Events;

namespace FlashSale.Infrastructure.Telemetry;

/// <summary>
/// Gắn <c>TraceId</c> và <c>SpanId</c> của <see cref="Activity.Current"/> vào mọi log event
/// (task 9.5, <c>Phase-2_Manual.md:1184</c>).
///
/// <para>
/// Mục đích là đường đi hai chiều mà spec <c>service-observability</c> § "Logs correlate to
/// traces" yêu cầu: đọc log thấy lỗi → copy trace id → dán vào Jaeger → thấy toàn bộ trace.
/// Không có hai field này thì log và trace là hai kho dữ liệu rời nhau.
/// </para>
///
/// <para>
/// <b>Vì sao tự viết thay vì thêm package <c>Serilog.Enrichers.Span</c>.</b> Toàn bộ nội dung
/// cần thiết là hai property đọc từ <see cref="Activity.Current"/> — một API của BCL, không
/// phải của OpenTelemetry. Một dependency thêm cho hai dòng code cũng là một version phải pin
/// và theo dõi. Cách này cũng cho quyền chọn ĐÚNG format: <c>ActivityTraceId.ToHexString()</c>
/// ra đúng chuỗi hex 32 ký tự mà thanh search của Jaeger nhận, còn <c>ToString()</c> của
/// <see cref="Activity"/> thì không.
/// </para>
///
/// <para>
/// <b>Không log gì khi không có Activity</b> (ví dụ log lúc startup, trước khi request đầu tiên
/// tới). Ghi <c>TraceId: ""</c> sẽ tạo ra một field rỗng trên mọi dòng log hạ tầng và làm
/// filter "có trace id" trở nên vô nghĩa.
/// </para>
/// </summary>
public sealed class TraceContextEnricher : ILogEventEnricher
{
    /// <summary>Tên property trace id trong log event. Trùng quy ước của OTel/Jaeger.</summary>
    public const string TraceIdProperty = "TraceId";

    /// <summary>Tên property span id trong log event.</summary>
    public const string SpanIdProperty = "SpanId";

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        ArgumentNullException.ThrowIfNull(propertyFactory);

        var activity = Activity.Current;
        if (activity is null)
        {
            return;
        }

        // AddOrUpdateProperty, không phải AddPropertyIfAbsent: nếu một enricher khác đã đặt
        // TraceId thì giá trị của Activity.Current mới là giá trị đúng ở thời điểm này.
        logEvent.AddOrUpdateProperty(propertyFactory.CreateProperty(
            TraceIdProperty, activity.TraceId.ToHexString()));
        logEvent.AddOrUpdateProperty(propertyFactory.CreateProperty(
            SpanIdProperty, activity.SpanId.ToHexString()));
    }
}

/// <summary>
/// Extension để bật <see cref="TraceContextEnricher"/> từ cấu hình Serilog của mỗi service.
/// </summary>
public static class TraceContextEnricherExtensions
{
    /// <summary>
    /// Thêm trace/span id vào mọi log event.
    ///
    /// <para>
    /// Gọi trong code (không qua <c>appsettings.json</c> "Enrich": [...]) là có chủ đích: cấu
    /// hình bằng chuỗi trong file config chỉ tìm được enricher qua assembly scanning, nên gõ sai
    /// tên sẽ im lặng không enrich gì. Gọi tường minh thì lệch tên là lỗi biên dịch.
    /// </para>
    /// </summary>
    public static LoggerConfiguration WithFlashSaleTraceContext(
        this LoggerEnrichmentConfiguration enrichment)
    {
        ArgumentNullException.ThrowIfNull(enrichment);
        return enrichment.With<TraceContextEnricher>();
    }
}
