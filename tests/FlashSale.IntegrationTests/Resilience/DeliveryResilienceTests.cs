using System.Collections.Concurrent;
using System.Diagnostics;
using FlashSale.Application.Messages;
using FlashSale.Infrastructure.Messaging;
using MassTransit;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace FlashSale.IntegrationTests.Resilience;

/// <summary>
/// Group 8 (task 8.5) — kiểm chứng delivery resilience trên RabbitMQ THẬT của fixture.
///
/// <para>
/// <b>Vì sao dựng bus riêng thay vì dùng bus của fixture.</b> Hai trong bốn điều task 8.5 yêu
/// cầu chứng minh cần một consumer LUÔN THROW để đẩy message vào <c>_error</c>. Thêm consumer
/// đó vào bus của fixture nghĩa là mọi test khác trong collection cũng phải sống chung với nó.
/// Bus riêng dùng ĐÚNG helper production
/// (<see cref="MassTransitExtensions.UseFlashSaleMessageRetry"/>) trên cùng broker container,
/// nên vẫn đo policy thật, không phải một bản mô phỏng.
/// </para>
///
/// <para>
/// Retry base là 1s→2s→4s (PRD DD-3) + jitter tới +50%, nên một message cạn retry mất tối đa
/// ~1.5+3+6 = 10.5s. Mọi timeout dưới đây tính từ con số đó, không chọn bừa.
/// </para>
/// </summary>
[Collection("Integration")]
public class DeliveryResilienceTests(IntegrationTestFixture fixture)
{
    /// <summary>Message của test này — nằm trong namespace riêng nên không đụng message production.</summary>
    public record AlwaysFailsMessage(Guid Id);

    /// <summary>
    /// Consumer luôn throw. Ghi lại mốc thời gian của TỪNG attempt để test jitter (8.2b) đo được
    /// khoảng cách giữa các lần retry, chứ không chỉ đếm số lần.
    /// </summary>
    public class AlwaysFailsConsumer : IConsumer<AlwaysFailsMessage>
    {
        private static readonly ConcurrentDictionary<Guid, List<long>> _attemptTicks = new();

        public Task Consume(ConsumeContext<AlwaysFailsMessage> context)
        {
            long nowMs = Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;
            var list = _attemptTicks.GetOrAdd(context.Message.Id, _ => []);
            lock (list)
            {
                list.Add(nowMs);
            }

            throw new InvalidOperationException("deliberate permanent failure (task 8.5)");
        }

        public static int AttemptCount(Guid id)
            => _attemptTicks.TryGetValue(id, out var list) ? CountOf(list) : 0;

        /// <summary>Khoảng cách (ms) giữa attempt thứ n và n+1; null nếu chưa đủ attempt.</summary>
        public static long? GapMs(Guid id, int fromAttemptIndex)
        {
            if (!_attemptTicks.TryGetValue(id, out var list))
            {
                return null;
            }

            lock (list)
            {
                if (list.Count <= fromAttemptIndex + 1)
                {
                    return null;
                }

                return list[fromAttemptIndex + 1] - list[fromAttemptIndex];
            }
        }

        private static int CountOf(List<long> list)
        {
            lock (list)
            {
                return list.Count;
            }
        }
    }

    private static async Task<(IBusControl Bus, ServiceProvider Provider)> StartBusAsync(
        IntegrationTestFixture fixture, string queueName)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMassTransit(x =>
        {
            x.AddConsumer<AlwaysFailsConsumer>();
            x.UsingRabbitMq((context, cfg) =>
            {
                (string host, ushort port, string user, string pass) = fixture.RabbitMqCoordinates;
                cfg.Host(host, port, "/", h => { h.Username(user); h.Password(pass); });

                cfg.ReceiveEndpoint(queueName, e =>
                {
                    // ĐÚNG policy production, không phải một bản copy: 3 retry, base 1s→2s→4s + jitter.
                    e.UseFlashSaleMessageRetry();
                    e.ConfigureConsumer<AlwaysFailsConsumer>(context);
                });
            });
        });

        var provider = services.BuildServiceProvider();
        var bus = provider.GetRequiredService<IBusControl>();
        await bus.StartAsync();
        return (bus, provider);
    }

    // ─── 8.5: retry 3 lần rồi vào _error ─────────────────────────────────────────

    [Fact]
    public async Task AlwaysFailing_Consumer_IsRetried_3Times_ThenLandsIn_ErrorQueue()
    {
        string queue = $"resilience-probe-{Guid.NewGuid():N}";
        var (bus, provider) = await StartBusAsync(fixture, queue);
        var id = Guid.NewGuid();

        try
        {
            await bus.Publish(new AlwaysFailsMessage(id));

            // 4 attempt = 1 lần đầu + 3 retry (PRD DD-3, retryLimit 3).
            bool reached = await WaitUntilAsync(
                () => AlwaysFailsConsumer.AttemptCount(id) >= 4, TimeSpan.FromSeconds(40));

            reached.Should().BeTrue(
                "the message must be attempted 4 times (1 + 3 retries) within the ~10.5s worst-case window");

            // Chờ thêm một nhịp để chắc chắn KHÔNG có attempt thứ 5 — retryLimit phải là trần,
            // không phải sàn. Thiếu bước này thì một policy retry vô hạn cũng pass.
            await Task.Delay(TimeSpan.FromSeconds(3));
            AlwaysFailsConsumer.AttemptCount(id).Should().Be(
                4, "retryLimit 3 is a ceiling: exactly 3 retries after the first attempt, no more");

            // _error queue do MassTransit tự tạo cạnh endpoint.
            int errorDepth = await WaitForQueueDepthAsync($"{queue}_error", 1, TimeSpan.FromSeconds(20));
            errorDepth.Should().BeGreaterThanOrEqualTo(
                1, "a message that exhausted its retries must be dead-lettered, not silently dropped");
        }
        finally
        {
            await bus.StopAsync();
            await provider.DisposeAsync();
        }
    }

    // ─── 8.2b: jitter — nhiều message fail cùng lúc KHÔNG retry đồng loạt ────────

    [Fact]
    public async Task Retry_Backoff_IsJittered_SoConcurrentFailures_DoNotRetryInLockstep()
    {
        string queue = $"resilience-jitter-{Guid.NewGuid():N}";
        var (bus, provider) = await StartBusAsync(fixture, queue);

        try
        {
            var ids = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();

            // Publish cùng một thời điểm: đây là kịch bản mà lockstep gây hại — cả cụm
            // message đập vào dependency đang hỏng ở đúng cùng một mốc.
            await Task.WhenAll(ids.Select(id => bus.Publish(new AlwaysFailsMessage(id))));

            // Chỉ cần tới attempt thứ 2 của mỗi message là đã có một khoảng retry đo được.
            bool ready = await WaitUntilAsync(
                () => ids.All(id => AlwaysFailsConsumer.GapMs(id, 0).HasValue),
                TimeSpan.FromSeconds(45));

            ready.Should().BeTrue("every message must reach its first retry to have a measurable gap");

            long[] gaps = ids.Select(id => AlwaysFailsConsumer.GapMs(id, 0)!.Value).ToArray();

            // Base interval đầu tiên là 1s, jitter +0…50% → mỗi gap phải nằm trong [1s, 1.5s]
            // cộng một chút overhead của broker/scheduler. Kiểm tra biên dưới quan trọng hơn:
            // jitter KHÔNG được rút ngắn backoff xuống dưới mốc 1s của DD-3.
            gaps.Should().OnlyContain(
                g => g >= 900,
                "jitter only ADDS to the base interval — it must never pull a retry below DD-3's 1s floor");

            // Cái đang chứng minh: các gap KHÁC NHAU. Với r.Exponential(...) mọi message dùng
            // đúng một interval (đo trên assembly thật: 2135ms cho mọi lần gọi trên cùng
            // instance), nên spread sẽ ~0 và assert này đỏ — đúng như task 8.2b mô tả.
            long spread = gaps.Max() - gaps.Min();
            spread.Should().BeGreaterThan(
                100,
                $"6 messages failing at the same instant must retry on spread-out offsets, "
                + $"not in lockstep (gaps observed: {string.Join(", ", gaps)} ms)");
        }
        finally
        {
            await bus.StopAsync();
            await provider.DisposeAsync();
        }
    }

    // ─── 8.5: không có exchange x-delayed-message ở bất kỳ đâu ───────────────────

    [Fact]
    public void Broker_HasNo_XDelayedMessage_ExchangeType_SoNoneCanEverBeDeclared()
    {
        // design Decision 5: repo CỐ Ý không cài plugin rabbitmq_delayed_message_exchange.
        // Chứng minh mạnh hơn "không tìm thấy exchange nào tên như vậy": chính KIỂU
        // x-delayed-message không tồn tại trên broker. Nếu kiểu không tồn tại mà mọi service
        // vẫn start và chạy được, thì không dòng code nào trong solution có thể đã khai báo
        // thành công một exchange kiểu đó — điều mà một lần grep không bao giờ kết luận được.
        using var connection = fixture.CreateRawAmqpConnection();
        using var channel = connection.CreateModel();

        var declare = () => channel.ExchangeDeclare(
            exchange: $"probe-delayed-{Guid.NewGuid():N}",
            type: "x-delayed-message",
            durable: false,
            autoDelete: true,
            arguments: new Dictionary<string, object> { ["x-delayed-type"] = "direct" });

        // Assert vào CHÍNH câu broker trả về. Lưu ý design.md Decision 5 dự đoán
        // "503 COMMAND_INVALID"; RabbitMQ 3.13 thật trả "406 PRECONDITION_FAILED - unknown
        // exchange type 'x-delayed-message'". Bám vào mã lỗi phỏng đoán sẽ cho một test đỏ
        // trên một hệ thống đang hoạt động đúng, nên assert vào phần bất biến: kiểu exchange
        // không tồn tại. (Ghi lại lệch này ở task 8.1 trong tasks.md.)
        declare.Should().Throw<OperationInterruptedException>(
            "a stock rabbitmq:3.13 broker has no x-delayed-message type; if this ever succeeds, "
            + "the plugin was installed and Decision 5's premise no longer holds")
            .Which.Message.Should().Contain("unknown exchange type 'x-delayed-message'");
    }

    // ─── 8.5 + 8.3: expiry 5 phút nằm trong delay queue đúng shape TTL+DLX ───────

    [Fact]
    public async Task Expiry_ScheduledFor5Minutes_LandsIn_DelayQueue_WithTtlAndDlx()
    {
        // 8.5 yêu cầu "an expiry check scheduled for 5 min fires via TTL→DLX". Không thể chờ
        // 5 phút trong suite, nên chứng minh tách làm hai nửa, cả hai đều đo trên broker thật:
        //
        //   (1) Ở ĐÂY: scheduler thật đưa message VÀO ĐƯỢC queue delay 5 phút, và message NẰM
        //       LẠI đó (không bị receiver rỗng ăn sớm), với đúng x-message-ttl=300000 +
        //       x-dead-letter-exchange=order-expiry.
        //   (2) ExpiryFlowTests: chặng TTL→DLX→consumer thật sự giao message và order bị
        //       CANCELLED — qua queue TTL 0, cùng một cơ chế, không phải chờ.
        //
        // Ngoài suite, chặng TTL đã được đo trực tiếp trên RabbitMQ 3.13: một queue TTL 6s khai
        // báo đúng shape này giao message tới consumer sau ~6.06s.
        using var scope = fixture.CreateTestScope();
        var scheduler = scope.ServiceProvider.GetRequiredService<IExpirySchedulerService>();

        var orderId = Guid.NewGuid();

        // ReEnqueueCount 0 + ScheduledFor tương lai → nhánh order-expiry-delay-5min.
        await scheduler.ScheduleAsync(new OrderExpiryMessage(
            orderId,
            CampaignId: Guid.NewGuid(),
            UserId: Guid.NewGuid(),
            ReEnqueueCount: 0,
            ScheduledFor: DateTimeOffset.UtcNow.AddMinutes(5)));

        using var connection = fixture.CreateRawAmqpConnection();
        using var channel = connection.CreateModel();

        // Passive declare: đọc trạng thái, không tạo và không đổi gì.
        int depth = await WaitForQueueDepthAsync("order-expiry-delay-5min", 1, TimeSpan.FromSeconds(15));
        depth.Should().BeGreaterThanOrEqualTo(
            1,
            "ScheduleAsync must actually place the message in the 5-minute delay queue — before the "
            + "exchange: address fix it hung on precondition_failed and nothing arrived");

        // Message phải NẰM LẠI: TTL chưa hết thì không ai được lấy nó ra.
        await Task.Delay(TimeSpan.FromSeconds(3));
        var stillThere = channel.QueueDeclarePassive("order-expiry-delay-5min");
        ((int)stillThere.MessageCount).Should().BeGreaterThanOrEqualTo(
            1,
            "the delay queue's empty receiver must NOT consume the message early — that would "
            + "collapse the 5-minute delay to zero");
    }

    // ─── helpers ─────────────────────────────────────────────────────────────────

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(100);
        }

        return condition();
    }

    /// <summary>
    /// Poll độ sâu queue bằng passive declare. Mỗi vòng dùng connection riêng: một passive
    /// declare vào queue chưa tồn tại làm channel chết, nên tái dùng channel sẽ cho lỗi giả.
    /// </summary>
    private async Task<int> WaitForQueueDepthAsync(string queue, int expected, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        int last = 0;
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                using var connection = fixture.CreateRawAmqpConnection();
                using var channel = connection.CreateModel();
                last = (int)channel.QueueDeclarePassive(queue).MessageCount;
                if (last >= expected)
                {
                    return last;
                }
            }
            catch (OperationInterruptedException)
            {
                // Queue chưa tồn tại — MassTransit tạo _error lazily lúc dead-letter đầu tiên.
            }

            await Task.Delay(300);
        }

        return last;
    }
}
