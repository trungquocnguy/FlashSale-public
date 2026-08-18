namespace FlashSale.Api.Middleware;

/// <summary>
/// Công tắc bật/tắt hai middleware chống tải: rate limit và queue-depth shedding (task 5.7).
///
/// <para>
/// Đọc từ <c>IConfiguration</c> chứ KHÔNG hardcode <c>if (env.IsEnvironment("Testing")) return;</c>.
/// Lý do: <c>ConcurrencyTests</c> bắn 50 request đồng thời từ một host và assert mọi response là
/// 200 — tier per-IP 20 req/s sẽ phá nó, nên default dưới <c>Testing</c> phải là tắt. Nhưng
/// <c>RateLimitTests</c> (task 10.2) lại cần bật ngược lại trong cùng environment đó. Hardcode
/// theo environment thì không test nào bật lại được, và tính năng sẽ không có cách nào verify.
/// </para>
///
/// <para>
/// <b>Cách bật lại trong test:</b> set config key qua <c>ConfigureAppConfiguration</c> hoặc
/// biến môi trường <c>Throttling__RateLimit__Enabled=true</c> /
/// <c>Throttling__QueueDepth__Enabled=true</c>. Ví dụ trong một fixture riêng:
/// <code>
/// builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
///     new Dictionary&lt;string, string?&gt;
///     {
///         ["Throttling:RateLimit:Enabled"] = "true",
///         ["Throttling:QueueDepth:Enabled"] = "true"
///     }));
/// </code>
/// </para>
/// </summary>
public sealed class ThrottlingOptions
{
    public const string RateLimitEnabledKey = "Throttling:RateLimit:Enabled";
    public const string QueueDepthEnabledKey = "Throttling:QueueDepth:Enabled";

    public bool RateLimitEnabled { get; init; }

    public bool QueueDepthEnabled { get; init; }

    /// <summary>
    /// Default: bật ở mọi environment, TẮT dưới <c>Testing</c>. Config tường minh luôn thắng
    /// default, cả hai chiều — nên production có thể tắt tạm khi cần, và test có thể bật lại.
    /// </summary>
    public static ThrottlingOptions FromConfiguration(IConfiguration configuration, IHostEnvironment environment)
    {
        bool defaultEnabled = !environment.IsEnvironment("Testing");

        return new ThrottlingOptions
        {
            RateLimitEnabled = ReadBool(configuration, RateLimitEnabledKey, defaultEnabled),
            QueueDepthEnabled = ReadBool(configuration, QueueDepthEnabledKey, defaultEnabled)
        };
    }

    private static bool ReadBool(IConfiguration configuration, string key, bool defaultValue)
        => bool.TryParse(configuration[key], out bool parsed) ? parsed : defaultValue;
}
