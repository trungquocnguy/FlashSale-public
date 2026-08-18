using System.Diagnostics;
using MassTransit;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FlashSale.Infrastructure.Messaging;

/// <summary>
/// Làm cho bước drain của <see cref="GracefulShutdownExtensions"/> QUAN SÁT ĐƯỢC: SIGTERM đến lúc
/// nào, drain mất bao lâu, và ba cái trần nào đang thực sự có hiệu lực.
///
/// <para>
/// <b>Không phải log cho vui.</b> Bản thân drain do MassTransit làm, nên nếu không có gì log thì
/// một lần shutdown thành công và một lần host cắt ngang bus trông y như nhau trong log
/// (process chỉ đơn giản là biến mất). Yêu cầu spec "exits once they are complete OR a bounded
/// timeout elapses" chỉ kiểm chứng được nếu biết drain kết thúc sau bao nhiêu giây.
/// </para>
///
/// <para>
/// <b>Vì sao đọc <c>IOptions</c> thay vì log lại hằng số trong
/// <see cref="GracefulShutdownExtensions"/>.</b> Log hằng số chỉ chứng minh hằng số tồn tại.
/// Đọc <c>IOptions&lt;MassTransitHostOptions&gt;</c> và <c>IOptions&lt;HostOptions&gt;</c> là đọc
/// đúng instance mà <c>MassTransitHostedService</c> và <c>Host</c> dùng — nên dòng log này là
/// bằng chứng cấu hình đã LANDED, kể cả khi sau này có ai đó ghi đè nó ở host khác.
/// </para>
///
/// <para>
/// <b>Vì sao hook <c>IHostApplicationLifetime</c> chứ không dùng <c>StopAsync</c> của chính nó.</b>
/// Hosted service stop theo thứ tự ĐẢO ngược thứ tự register, nên <c>StopAsync</c> ở đây chỉ nhìn
/// được MỘT phía của bus (trước hoặc sau, tuỳ vị trí register) — không bao giờ cả hai.
/// <c>ApplicationStopping</c> fire TRƯỚC khi mọi hosted service stop và <c>ApplicationStopped</c>
/// fire SAU khi tất cả đã stop, nên cặp này bao trọn bước drain bất kể thứ tự register.
/// Đây cũng đúng thứ <c>Phase-2_Manual.md</c> Step 9.3 nói để verify:
/// "IHostApplicationLifetime.ApplicationStopping event fires".
/// </para>
/// </summary>
public sealed class ShutdownDrainLogger : IHostedService, IDisposable
{
    /// <summary>
    /// Literal mà test assert vào, để test không tự viết lại chuỗi của production
    /// (viết lại thì đổi log là test vẫn xanh trong khi log thật đã khác).
    /// </summary>
    public const string DrainStartingMessage = "Shutdown signal received — draining in-flight messages";

    /// <inheritdoc cref="DrainStartingMessage"/>
    public const string DrainFinishedMessage = "Drain finished";

    private readonly IHostApplicationLifetime _lifetime;
    private readonly MassTransitHostOptions _busOptions;
    private readonly HostOptions _hostOptions;
    private readonly ILogger<ShutdownDrainLogger> _logger;
    private readonly Stopwatch _drainClock = new();

    private CancellationTokenRegistration _stoppingRegistration;
    private CancellationTokenRegistration _stoppedRegistration;

    public ShutdownDrainLogger(
        IHostApplicationLifetime lifetime,
        IOptions<MassTransitHostOptions> busOptions,
        IOptions<HostOptions> hostOptions,
        ILogger<ShutdownDrainLogger> logger)
    {
        _lifetime = lifetime;
        _busOptions = busOptions.Value;
        _hostOptions = hostOptions.Value;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _stoppingRegistration = _lifetime.ApplicationStopping.Register(OnApplicationStopping);
        _stoppedRegistration = _lifetime.ApplicationStopped.Register(OnApplicationStopped);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Không làm gì: cả hai mốc log đều đi qua <c>IHostApplicationLifetime</c> — xem doc-comment
    /// của class về lý do <c>StopAsync</c> không bao trọn được bước drain.
    /// </summary>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private void OnApplicationStopping()
    {
        _drainClock.Restart();

        _logger.LogInformation(
            "{DrainMessage} (bus stop timeout {StopTimeout}, consumer cancel timeout "
            + "{ConsumerStopTimeout}, host shutdown timeout {HostShutdownTimeout})",
            DrainStartingMessage,
            _busOptions.StopTimeout,
            _busOptions.ConsumerStopTimeout,
            _hostOptions.ShutdownTimeout);

        // StopTimeout = null là mặc định của MassTransit và nghĩa là chờ consumer VÔ HẠN — đúng
        // thứ PRD P0-6 cấm. Cảnh báo ở đây vì đó là lỗi cấu hình chỉ lộ ra khi có một message
        // treo lúc deploy, tức là đúng lúc không ai muốn phát hiện nó.
        if (_busOptions.StopTimeout is null)
        {
            _logger.LogWarning(
                "MassTransitHostOptions.StopTimeout is not configured — the drain is unbounded and "
                + "a stuck consumer will hold this process open. Call AddFlashSaleGracefulShutdown().");
        }
    }

    private void OnApplicationStopped()
    {
        _drainClock.Stop();

        _logger.LogInformation(
            "{DrainMessage} after {ElapsedMs} ms",
            DrainFinishedMessage,
            _drainClock.ElapsedMilliseconds);
    }

    public void Dispose()
    {
        // Dispose ở đây, KHÔNG ở StopAsync: StopAsync chạy trước ApplicationStopped, nên dispose
        // registration tại đó sẽ tự xoá mất chính dòng log "Drain finished". Container dispose
        // hosted service sau cùng, khi cả hai callback đã chạy xong.
        _stoppingRegistration.Dispose();
        _stoppedRegistration.Dispose();
    }
}
