using FlashSale.Infrastructure.Messaging;
using FluentAssertions;
using MassTransit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace FlashSale.IntegrationTests.Operational;

/// <summary>
/// Task 10.2 / 11.1 — <c>GracefulShutdown_DrainsMessages</c>, tên mà
/// <c>Phase-2_Manual.md:1052</c> gọi đích danh.
///
/// <para>
/// <b>Test này assert CẤU HÌNH, không assert việc drain diễn ra.</b> Đó là quyết định có chủ
/// đích, không phải đi đường tắt. Cơ chế drain nằm trong <c>MassTransitHostedService</c> —
/// <c>IBusControl.StopAsync</c> dừng receive endpoint rồi chờ consumer. Viết lại nó trong test
/// nghĩa là test chính MassTransit, không phải test code của mình. Thứ code này SỞ HỮU là ba
/// trần thời gian, và ba trần đó mới là chỗ từng sai: cả <c>StopTimeout</c> và
/// <c>ConsumerStopTimeout</c> mặc định đều <c>null</c>, nghĩa là bus chờ VÔ HẠN và
/// <c>ConsumeContext.CancellationToken</c> không bao giờ được cancel.
/// </para>
///
/// <para>
/// Hành vi drain THẬT đã được verify trên stack container ở Phase 3a bằng SIGTERM thật: worker
/// thoát với exit code 0 trong trần 35s, log drain có ghi, không order trùng nào sau redeliver,
/// và worker còn lại xử lý hết backlog. Xem <c>docs/journey/02-phase-3a.md</c>. Một
/// <c>WebApplicationFactory</c> không nhận được SIGTERM nên không thể tái hiện điều đó ở đây.
/// </para>
///
/// <para>
/// <b>Vì sao dựng <see cref="ServiceCollection"/> riêng thay vì đọc từ fixture:</b>
/// <c>AddFlashSaleGracefulShutdown()</c> chỉ được gọi từ <c>Worker/Program.cs</c> — Api là
/// producer-only trong production nên KHÔNG gọi nó, và fixture dựng host Api. Assert qua fixture
/// sẽ đo default của .NET chứ không đo cấu hình này (đã thử: <c>StopTimeout</c> ra null,
/// <c>ShutdownTimeout</c> ra 30s mặc định). Gọi thẳng extension method là cách duy nhất kiểm
/// đúng thứ nó thiết lập.
/// </para>
/// </summary>
public class GracefulShutdownTests
{
    /// <summary>Đúng những gì Worker/Program.cs làm, không hơn.</summary>
    private static ServiceProvider BuildWorkerLikeServices()
    {
        var services = new ServiceCollection();
        services.AddFlashSaleGracefulShutdown();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void MassTransitHostOptions_HaveBoundedStopTimeouts()
    {
        using var provider = BuildWorkerLikeServices();
        var options = provider.GetRequiredService<IOptions<MassTransitHostOptions>>().Value;

        // StopTimeout = null nghĩa là bus chờ consumer vô hạn — một consumer treo sẽ giữ
        // process sống mãi, và orchestrator cuối cùng phải SIGKILL. Đó là mất message, không
        // phải graceful.
        options.StopTimeout.Should().NotBeNull("null = chờ vô hạn");
        options.StopTimeout.Should().Be(GracefulShutdownExtensions.DrainTimeout);

        // ConsumerStopTimeout = null nghĩa là ConsumeContext.CancellationToken KHÔNG bao giờ
        // được cancel lúc shutdown — consumer đang chạy không nhận được tín hiệu nào để dừng
        // sạch (rollback transaction, nhả lock).
        options.ConsumerStopTimeout.Should().NotBeNull("null = consumer không bao giờ bị cancel");
        options.ConsumerStopTimeout.Should().Be(GracefulShutdownExtensions.ConsumerCancelTimeout);
    }

    [Fact]
    public void ConsumerCancelTimeout_LeavesHeadroomBeforeDrainDeadline()
    {
        // MassTransit YÊU CẦU ConsumerStopTimeout <= StopTimeout. Nhưng bằng nhau cũng vô
        // dụng: consumer bị cancel đúng lúc bus hết kiên nhẫn thì không còn thời gian dọn dẹp.
        GracefulShutdownExtensions.ConsumerCancelTimeout
            .Should().BeLessThan(GracefulShutdownExtensions.DrainTimeout);

        (GracefulShutdownExtensions.DrainTimeout - GracefulShutdownExtensions.ConsumerCancelTimeout)
            .Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(5),
                "cần khoảng trống để consumer thấy cancel rồi kết thúc sạch");
    }

    [Fact]
    public void HostShutdownTimeout_ExceedsDrainTimeout()
    {
        using var provider = BuildWorkerLikeServices();
        var hostOptions = provider.GetRequiredService<IOptions<HostOptions>>().Value;

        // Default của HostOptions.ShutdownTimeout đúng bằng 30s — TRÙNG KHÍT DrainTimeout.
        // Hai trần cùng hết hạn một lúc thì việc process thoát vì bus drain xong hay vì host
        // cắt ngang trở thành một cuộc đua, và log khác nhau giữa các lần chạy. Nới host lên
        // làm trần của bus là cái QUYẾT ĐỊNH, host chỉ là lưới an toàn.
        hostOptions.ShutdownTimeout.Should().BeGreaterThan(
            GracefulShutdownExtensions.DrainTimeout,
            "host cắt trước khi bus drain xong thì 'graceful' chỉ còn trên giấy");
        hostOptions.ShutdownTimeout.Should().Be(GracefulShutdownExtensions.HostShutdownTimeout);
    }

    [Fact]
    public void DrainTimeout_MatchesTheDocumentedThirtySeconds()
    {
        // Phase-2_Manual.md:1036-1048 nêu 30s. Hằng số là public để test assert vào đúng con số
        // production thay vì hardcode lại — nếu ai đổi giá trị đó, test này không im lặng theo.
        GracefulShutdownExtensions.DrainTimeout.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void DrainLogger_IsRegisteredSoShutdownIsObservable()
    {
        var services = new ServiceCollection();
        services.AddFlashSaleGracefulShutdown();

        // Kiểm tra DESCRIPTOR, không resolve instance: ShutdownDrainLogger cần
        // IHostApplicationLifetime, thứ chỉ có khi chạy trong một Host thật. Resolve ở đây sẽ
        // fail vì thiếu dependency của HOST, không phải vì đăng ký sai — một lỗi nói về môi
        // trường test chứ không nói gì về code.
        //
        // ShutdownDrainLogger là thứ duy nhất khiến việc drain NHÌN THẤY ĐƯỢC trong log. Không
        // có nó thì shutdown 30s và shutdown 1s trông y như nhau từ bên ngoài. Log này chính là
        // bằng chứng dùng để verify SIGTERM thật ở Phase 3a.
        services.Should().ContainSingle(
            d => d.ServiceType == typeof(IHostedService)
                 && d.ImplementationType == typeof(ShutdownDrainLogger),
            "đúng một drain logger — hai bản sẽ log hai lần và làm sai số đo elapsed");
    }
}
