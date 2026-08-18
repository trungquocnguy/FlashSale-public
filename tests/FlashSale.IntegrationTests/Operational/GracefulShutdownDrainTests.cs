using System.Diagnostics;
using MassTransit;

namespace FlashSale.IntegrationTests.Operational;

/// <summary>
/// Lấp nửa còn lại của <see cref="GracefulShutdownTests"/> (audit 2026-08-11): file đó assert
/// CẤU HÌNH drain (ba trần thời gian + observer trong DI), còn file này assert HÀNH VI drain
/// diễn ra thật — message đang xử lý dở phải HOÀN TẤT trước khi bus dừng xong.
///
/// <para>
/// <b>Vì sao test này phân biệt được drain với hard-stop.</b> Consumer kẹt 3 giây;
/// <c>StopAsync</c> được gọi khi nó mới chạy được ~vài ms. Nếu bus DRAIN, <c>StopAsync</c>
/// chờ consumer xong rồi mới trả về → <c>Completed</c> đã set VÀ stop mất ≥ ~1 giây. Nếu bus
/// hard-stop, <c>StopAsync</c> trả về ngay trong khi delay của consumer chưa xong →
/// <c>Completed</c> chưa set → test đỏ. Cả hai assert cùng chận hai failure mode.
/// </para>
///
/// <para>
/// Broker thật, consumer chậm thật, <c>StopAsync</c> là đúng entry point
/// <c>MassTransitHostedService</c> đi khi host dừng. <c>WebApplicationFactory</c> không nhận
/// SIGTERM nên không thể tái hiện SIGTERM y hệt Phase 3a (việc đó verify bằng tay, xem
/// doc-comment của <see cref="GracefulShutdownTests"/>); đây là xấp xỉ gần nhất trong tiến
/// trình: cùng đường stop, cùng semantics drain.
/// </para>
/// </summary>
[Collection("Integration")]
public class GracefulShutdownDrainTests(IntegrationTestFixture fixture)
{
    /// <summary>Message namespace riêng — không đụng message production.</summary>
    public record SlowMessage(Guid Id);

    /// <summary>
    /// Consumer kẹt 3 giây. <c>Task.Delay</c> nhận <c>CancellationToken.None</c> — nếu bus
    /// cancel nó giữa chừng, delay vẫn chạy tới cùng và <c>Completed</c> vẫn set sau khi
    /// <c>StopAsync</c> đã trả về. Đó chính là lý do assert vào trạng thái NGAY SAU
    /// <c>StopAsync</c>: drain → đã xong; hard-stop → chưa xong.
    /// </summary>
    public class SlowConsumer : IConsumer<SlowMessage>
    {
        private static readonly TaskCompletionSource<bool> _started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static readonly TaskCompletionSource<bool> _completed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static Task Started => _started.Task;
        public static Task Completed => _completed.Task;

        public async Task Consume(ConsumeContext<SlowMessage> context)
        {
            _started.TrySetResult(true);
            await Task.Delay(TimeSpan.FromSeconds(3), CancellationToken.None);
            _completed.TrySetResult(true);
        }
    }

    [Fact]
    public async Task StopAsync_DrainsInFlightConsumer_BeforeReturning()
    {
        // Bus riêng trỏ vào broker của fixture — cùng pattern StartBusAsync của
        // DeliveryResilienceTests: production policy trên broker thật, không chạm bus của
        // collection (nó dùng chung cho mọi test khác).
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMassTransit(x =>
        {
            x.SetKebabCaseEndpointNameFormatter();
            x.AddConsumer<SlowConsumer>();
            x.UsingRabbitMq((context, cfg) =>
            {
                var (host, port, user, pass) = fixture.RabbitMqCoordinates;
                cfg.Host(host, port, "/", h => { h.Username(user); h.Password(pass); });
                cfg.ConfigureEndpoints(context);
            });
        });

        var provider = services.BuildServiceProvider();
        var bus = provider.GetRequiredService<IBusControl>();
        try
        {
            await bus.StartAsync();

            await bus.Publish(new SlowMessage(Guid.NewGuid()));
            await SlowConsumer.Started.WaitAsync(TimeSpan.FromSeconds(10));

            // Stop NGAY khi consumer mới vào — đúng kịch bản SIGTERM đến giữa chừng.
            var sw = Stopwatch.StartNew();
            await bus.StopAsync().WaitAsync(TimeSpan.FromSeconds(30));
            sw.Stop();

            SlowConsumer.Completed.IsCompleted.Should().BeTrue(
                "StopAsync must drain the in-flight consumer before returning, " +
                "not abandon it mid-processing");
            sw.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1),
                "stop should have waited for most of the consumer's remaining work, " +
                "not returned while the consumer still had ~3s left");
        }
        finally
        {
            await provider.DisposeAsync();
        }
    }
}
