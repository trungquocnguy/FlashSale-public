extern alias sse;

using FlashSale.Infrastructure.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using SseConnectionRegistry = sse::FlashSale.SseService.Services.ConnectionRegistry;
using SseRedisSubscriber = sse::FlashSale.SseService.Services.RedisSubscriberHostedService;
using SseRoutes = sse::FlashSale.SseService.Endpoints.SseEndpoints;

namespace FlashSale.IntegrationTests.Fixtures;

/// <summary>
/// Host chạy ĐÚNG endpoint SSE production trên Kestrel thật, để task 7.4 kiểm chứng được
/// hành vi streaming (header flush, frame, heartbeat, disconnect) chứ không chỉ hành vi
/// của một handler gọi trực tiếp.
///
/// <para>
/// <b>Vì sao là Kestrel riêng, không phải <c>WebApplicationFactory</c>.</b> SSE là một
/// response không bao giờ kết thúc; thứ cần chứng minh là client nhận được frame TRONG KHI
/// request còn mở. Ngoài ra <c>WebApplicationFactory&lt;sse::Program&gt;</c> sẽ chạy entry
/// point của SseService, nơi <c>Jwt:Secret</c> và <c>Redis:ConnectionString</c> được đọc
/// EAGER trước <c>builder.Build()</c> — cùng cái bẫy đã ghi ở <see cref="IntegrationTestFixture"/>
/// cho <c>PaymentService:BaseUrl</c>, và cách duy nhất vá được là set environment variable
/// cho cả process. Không đáng, vì Redis connection string của Testcontainers là động.
/// </para>
///
/// <para>
/// <b>Các type dưới đây là type production, không phải bản copy:</b> route + handler
/// (<c>SseEndpoints.MapSseEndpoints</c>), <c>ConnectionRegistry</c>,
/// <c>RedisSubscriberHostedService</c> và <c>JwtQueueTokenService</c>. Chỉ có phần
/// <i>composition</i> (4 dòng register) là mirror của <c>SseService/Program.cs:65-77</c>.
/// Đó là cái giá đã biết: thêm một registration vào Program.cs mà quên ở đây thì test
/// không phát hiện. Đổi lại, không có dòng logic nào bị nhân bản.
/// </para>
///
/// <para>
/// Cấu hình JWT KHÔNG hardcode: nó được copy từ <c>IConfiguration</c> của chính Api host.
/// Api phát <c>queueToken</c>, SseService verify — hai bên phải cùng secret/issuer/audience,
/// nên lấy thẳng từ nguồn của Api biến sự trùng khớp đó thành điều kiện của test thay vì
/// một hằng số thứ hai có thể trôi.
/// </para>
/// </summary>
public sealed class SseTestHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    private SseTestHost(WebApplication app, string baseAddress)
    {
        _app = app;
        BaseAddress = baseAddress;
    }

    /// <summary>Địa chỉ Kestrel đã bind (port động).</summary>
    public string BaseAddress { get; }

    /// <summary>
    /// Chu kỳ heartbeat THẬT của production (<c>SseEndpoints.HeartbeatInterval</c>) — test
    /// heartbeat (task 7.4) chờ đúng bằng giá trị này, không hardcode 30s lần thứ hai.
    /// </summary>
    public static TimeSpan HeartbeatInterval => SseRoutes.HeartbeatInterval;

    private SseConnectionRegistry Registry =>
        _app.Services.GetRequiredService<SseConnectionRegistry>();

    /// <summary>Số connection SSE đang mở — dùng để chứng minh <c>finally</c> có dọn registry.</summary>
    public int TotalConnections => Registry.GetTotalConnections();

    public HttpClient CreateClient() => new() { BaseAddress = new Uri(BaseAddress) };

    public static async Task<SseTestHost> StartAsync(
        string redisConnectionString,
        IConfiguration apiConfiguration,
        CancellationToken cancellationToken = default)
    {
        var builder = WebApplication.CreateSlimBuilder();

        // Thêm sau cùng nên thắng mọi source khác (bin của test có appsettings.json của Api).
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Secret"] = RequireApiValue(apiConfiguration, "Jwt:Secret"),
            ["Jwt:Issuer"] = RequireApiValue(apiConfiguration, "Jwt:Issuer"),
            ["Jwt:Audience"] = RequireApiValue(apiConfiguration, "Jwt:Audience")
        });

        // Port 0 = OS chọn port rỗi. Chạy song song nhiều host không đụng nhau.
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        // Log của host này không phải thứ đang test — giữ output của suite đọc được.
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        // Mirror SseService/Program.cs:65-77.
        builder.Services.AddSingleton<IQueueTokenService, JwtQueueTokenService>();
        builder.Services.AddSingleton<IConnectionMultiplexer>(
            _ => ConnectionMultiplexer.Connect(redisConnectionString));
        builder.Services.AddSingleton<SseConnectionRegistry>();
        builder.Services.AddHostedService<SseRedisSubscriber>();

        var app = builder.Build();

        // KHÔNG UseAuthentication/UseAuthorization: endpoint là AllowAnonymous và tự
        // validate token (design.md Decision 6). Nếu route đó cần authorization thì
        // host này sẽ fail ngay — đúng cái ta muốn biết.
        SseRoutes.MapSseEndpoints(app);

        await app.StartAsync(cancellationToken);

        // Sau StartAsync, app.Urls mang địa chỉ thật (đã resolve port 0).
        string baseAddress = app.Urls.First();

        return new SseTestHost(app, baseAddress);
    }

    /// <summary>
    /// Chờ registry về đúng số connection mong đợi. Register/Unregister xảy ra trên
    /// request thread của server, không đồng bộ với client — assert thẳng sẽ flaky.
    /// </summary>
    public async Task<bool> WaitForConnectionCountAsync(int expected, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (TotalConnections == expected)
            {
                return true;
            }

            await Task.Delay(50);
        }

        return TotalConnections == expected;
    }

    private static string RequireApiValue(IConfiguration configuration, string key)
        => configuration[key]
           ?? throw new InvalidOperationException(
               $"Api host has no '{key}' — SseService cannot verify a queueToken the Api signed with it.");

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
