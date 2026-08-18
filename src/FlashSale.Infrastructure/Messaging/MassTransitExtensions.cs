using FlashSale.Application.Messages;
using FlashSale.Infrastructure.Messaging.Consumers;
using MassTransit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FlashSale.Infrastructure.Messaging;

public static class MassTransitExtensions
{
    /// <summary>
    /// Tên queue của <see cref="OrderProcessingConsumer"/>, suy ra từ chính formatter
    /// đang dùng thay vì hardcode "order-processing" — đổi formatter thì tên này đi theo,
    /// còn hardcode sẽ âm thầm set x-max-priority cho một queue không tồn tại.
    /// </summary>
    public static string OrderProcessingQueueName { get; } =
        KebabCaseEndpointNameFormatter.Instance.Consumer<OrderProcessingConsumer>();

    /// <summary>
    /// Bật priority queue cho endpoint của <see cref="OrderProcessingConsumer"/>.
    ///
    /// <para>
    /// Phải đi qua <c>AddConfigureEndpointsCallback</c> vì endpoint đó do
    /// <c>cfg.ConfigureEndpoints(context)</c> tạo tự động — không có block
    /// <c>ReceiveEndpoint</c> nào để đặt queue argument vào. Callback lọc theo tên nên
    /// ba delay queue khai báo tường minh (chúng không đi qua ConfigureEndpoints) không
    /// bị ảnh hưởng.
    /// </para>
    ///
    /// <para>
    /// Public để <c>IntegrationTestFixture</c> (tự dựng bus riêng) dùng lại cùng một hook —
    /// nếu copy logic sang test thì test và production sẽ trôi khỏi nhau.
    /// </para>
    ///
    /// <para>
    /// CẢNH BÁO: queue argument của RabbitMQ là bất biến. Queue
    /// <c>order-processing</c> đã tồn tại mà chưa có <c>x-max-priority</c> sẽ làm
    /// service chết với <c>PRECONDITION_FAILED (406)</c> — phải xoá queue cũ trước
    /// (task 3.6).
    /// </para>
    /// </summary>
    public static void EnableOrderProcessingPriority(this IBusRegistrationConfigurator x)
    {
        x.AddConfigureEndpointsCallback((name, cfg) =>
        {
            if (name != OrderProcessingQueueName)
            {
                return;
            }

            if (cfg is IRabbitMqReceiveEndpointConfigurator rabbit)
            {
                // Emit x-max-priority = 5. Giữ nhỏ: RabbitMQ cấp phát cấu trúc nội bộ
                // cho từng mức priority, maxima lớn tốn memory mà không thêm lợi ích.
                rabbit.EnablePriority(MessagePriority.MaxPriority);
            }
        });
    }

    /// <summary>Biên độ jitter: +0…50% base interval (task 8.2b).</summary>
    private const double _retryJitterFraction = 0.5;

    /// <summary>
    /// Lịch retry base — PRD DD-3: 1s → 2s → 4s. Số phần tử CHÍNH LÀ retry limit (3).
    ///
    /// <para>
    /// Viết tường minh thay vì để <c>Exponential(...)</c> tự tính: cấu hình cũ
    /// <c>(3, 1s, 8s, 1s)</c> thực tế cho ~2.0s/2.6s/4.7s (đo trên assembly thật), tức là
    /// KHÔNG phải 1s→2s→4s như comment của nó nói. Ghi thẳng lịch của DD-3 ra đây thì con số
    /// trong code và con số trong PRD không thể trôi khỏi nhau nữa.
    /// </para>
    /// </summary>
    private static readonly TimeSpan[] _retryBaseIntervals =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4)
    ];

    /// <summary>Sàn cứng sau jitter — jitter chỉ cộng thêm nên đây cũng là base đầu tiên.</summary>
    private static readonly TimeSpan _retryMinInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Trần cứng sau jitter. 8s giữ nguyên từ cấu hình cũ — với lịch 3 attempt thì
    /// max thực tế là 4s + 50% = 6s, nên trần này KHÔNG bao giờ chạm tới. Nó không phải
    /// con số của PRD; giữ lại chỉ để một lần sửa lịch base trong tương lai không vô tình
    /// cho ra một interval dài vô hạn.
    /// </summary>
    private static readonly TimeSpan _retryMaxInterval = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Retry policy dùng chung cho MỌI consumer endpoint: 3 lần, base 1s→2s→4s (PRD DD-3)
    /// CỘNG jitter (PRD P0-8).
    ///
    /// <para>
    /// Public để <c>IntegrationTestFixture</c> gọi đúng hàm này thay vì tự viết lại
    /// <c>UseMessageRetry</c> — cùng lý do như <see cref="EnableOrderProcessingPriority"/>:
    /// một bản copy trong test sẽ khiến test xanh trên một policy mà production không chạy.
    /// </para>
    ///
    /// <para>
    /// Vì sao cần <see cref="JitteredRetryPolicy"/> chứ không phải <c>r.Exponential(...)</c>:
    /// xem doc-comment của chính class đó — <c>Exponential</c> random một lần trong
    /// constructor nên mọi message fail cùng lúc retry theo đúng một lịch.
    /// </para>
    /// </summary>
    public static void UseFlashSaleMessageRetry(this IConsumePipeConfigurator cfg)
    {
        // Vượt quá lịch này → message vào _error queue (DLQ auto của MassTransit),
        // và DeadLetterLoggingObserver log lại ở mức error (task 8.2c).
        cfg.UseMessageRetry(r => r.SetRetryPolicy(filter => new JitteredRetryPolicy(
            filter,
            _retryMinInterval,
            _retryMaxInterval,
            _retryJitterFraction,
            _retryBaseIntervals)));
    }

    /// <summary>
    /// Gắn <see cref="DeadLetterLoggingObserver"/> vào bus (task 8.2c).
    ///
    /// <para>
    /// Public và nhận <see cref="IBusRegistrationContext"/> để <c>IntegrationTestFixture</c>
    /// gắn đúng observer này bằng một dòng giống production — cùng lý do như
    /// <see cref="UseFlashSaleMessageRetry"/>.
    /// </para>
    ///
    /// <para>
    /// Gọi ở cấp bus (không phải per-endpoint): observer áp cho mọi consumer endpoint, nên một
    /// consumer thêm về sau không thể lọt khỏi dead-letter logging vì ai đó quên một dòng.
    /// </para>
    /// </summary>
    public static void UseFlashSaleDeadLetterLogging(
        this IRabbitMqBusFactoryConfigurator cfg,
        IBusRegistrationContext context)
    {
        cfg.ConnectConsumeObserver(
            new DeadLetterLoggingObserver(
                context.GetRequiredService<ILogger<DeadLetterLoggingObserver>>()));
    }

    /// <summary>
    /// Register MassTransit với RabbitMQ transport.
    /// Dùng cho API (producer) — không register consumers.
    /// </summary>
    public static IServiceCollection AddMessagingProducer(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddMassTransit(x =>
        {
            x.SetKebabCaseEndpointNameFormatter();

            x.UsingRabbitMq((context, cfg) =>
            {
                ConfigureRabbitMqHost(cfg, configuration);
                // Producer: không cần ConfigureEndpoints — không có consumer
            });
        });

        return services;
    }

    /// <summary>
    /// Register MassTransit với RabbitMQ + consumers (từ assembly).
    /// Dùng cho Worker.
    /// </summary>
    public static IServiceCollection AddMessagingConsumer<TConsumerAssemblyMarker>(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddMassTransit(x =>
        {
            x.SetKebabCaseEndpointNameFormatter();

            // Scan assembly chứa marker để tìm tất cả IConsumer<>
            x.AddConsumers(typeof(TConsumerAssemblyMarker).Assembly);

            // x-max-priority cho queue order-processing (PRD P1-3)
            x.EnableOrderProcessingPriority();

            x.UsingRabbitMq((context, cfg) =>
            {
                ConfigureRabbitMqHost(cfg, configuration);

                // TTL+DLX delay queues KHÔNG khai báo ở đây: ReceiveEndpoint luôn attach một
                // receiver, receiver đó hút message ra khỏi delay queue ngay và đẩy vào
                // {queue}_skipped, bóp TTL về 0. Topology do ExpiryTopologyDeclarer (raw AMQP)
                // tạo lúc khởi động — xem AddInfrastructure và doc-comment của class đó.

                // Retry: 3 lần, base 1s→2s→4s (PRD DD-3) + jitter (PRD P0-8, task 8.2b).
                // Vượt quá → message vào _error queue (DLQ auto của MassTransit).
                cfg.UseFlashSaleMessageRetry();

                // Dead-letter logging (task 8.2c) — chạy SAU UseMessageRetry nên chỉ thấy
                // exception khi retry đã hết, không log ở mỗi lần retry trung gian.
                cfg.UseFlashSaleDeadLetterLogging(context);

                // ConfigureEndpoints: auto-create queue cho mỗi consumer được register
                cfg.ConfigureEndpoints(context);
            });
        });

        return services;
    }

    private static void ConfigureRabbitMqHost(
    IRabbitMqBusFactoryConfigurator cfg,
    IConfiguration configuration)
    {
        string host = configuration["RabbitMQ:Host"]
            ?? throw new InvalidOperationException("RabbitMQ:Host is not configured");
        string username = configuration["RabbitMQ:Username"] ?? "guest";
        string password = configuration["RabbitMQ:Password"] ?? "guest";
        ushort port = ushort.TryParse(configuration["RabbitMQ:Port"], out ushort p) ? p : (ushort)5672;

        cfg.Host(host, port, "/", h =>
        {
            h.Username(username);
            h.Password(password);
        });
    }
}