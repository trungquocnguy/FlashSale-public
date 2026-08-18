using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace FlashSale.Infrastructure.Messaging;

/// <summary>
/// Khai báo topology delay expiry bằng raw AMQP (RabbitMQ.Client), KHÔNG qua MassTransit
/// <c>ReceiveEndpoint</c>.
///
/// <para>
/// <b>Vì sao phải raw AMQP.</b> Cách cũ khai báo ba delay queue bằng
/// <c>cfg.ReceiveEndpoint(queue, e => { e.SetQueueArgument("x-message-ttl", ...); ... })</c>.
/// Nó tạo queue với đúng argument, nhưng <c>ReceiveEndpoint</c> theo định nghĩa còn ATTACH một
/// receiver vào queue đó. Delay queue không có consumer nào cho <c>OrderExpiryMessage</c>, nên
/// receiver hút message ra ngay lập tức rồi đẩy vào <c>{queue}_skipped</c> — TTL không bao giờ
/// chạy và delay 5 phút bị bóp về 0.
/// </para>
///
/// <para>
/// <b>Đo trên broker thật</b> (A/B cùng broker, cùng TTL 20s, cùng DLX, gửi qua cùng
/// <c>exchange:</c> address):
/// <code>
///   t=2s   A(raw declare, no receiver): depth=1 skipped=0  |  B(ReceiveEndpoint): depth=0 skipped=1
///   t=12s  A(raw declare, no receiver): depth=1 skipped=0  |  B(ReceiveEndpoint): depth=0 skipped=1
/// </code>
/// Nhánh A giữ message đủ TTL; nhánh B mất message vào <c>_skipped</c> ngay ở lần poll đầu.
/// </para>
///
/// <para>
/// MassTransit 8.2.5 không có primitive nào khai báo queue mà không attach receiver — phản chiếu
/// <c>IRabbitMqBusFactoryConfigurator</c> và các extension method của nó chỉ ra <c>ReceiveEndpoint</c>
/// là đường duy nhất tạo queue. Nên topology này phải nằm ngoài MassTransit.
/// </para>
///
/// <para>
/// <b>Idempotent.</b> <c>ExchangeDeclare</c>/<c>QueueDeclare</c>/<c>QueueBind</c> lặp lại với cùng
/// tham số là no-op ở phía broker, nên gọi mỗi lần khởi động là an toàn. Hàm này KHÔNG delete,
/// KHÔNG purge, KHÔNG redeclare với argument khác — argument phải khớp chính xác cái broker dev
/// đang có (<c>x-message-ttl</c> 300000/120000/0 + <c>x-dead-letter-exchange: order-expiry</c>),
/// nếu lệch thì broker trả <c>406 PRECONDITION_FAILED - inequivalent arg</c>.
/// </para>
/// </summary>
public sealed class ExpiryTopologyDeclarer(
    IConfiguration configuration,
    ILogger<ExpiryTopologyDeclarer> logger)
{
    /// <summary>
    /// Tạo exchange DLX + ba delay queue (mỗi queue kèm một fanout exchange cùng tên để
    /// <c>ISendEndpointProvider.GetSendEndpoint("exchange:{queue}")</c> có chỗ publish vào).
    /// </summary>
    public void Declare()
    {
        var factory = new ConnectionFactory
        {
            HostName = configuration["RabbitMQ:Host"] ?? "localhost",
            Port = int.TryParse(configuration["RabbitMQ:Port"], out int port) ? port : 5672,
            UserName = configuration["RabbitMQ:Username"] ?? "guest",
            Password = configuration["RabbitMQ:Password"] ?? "guest"
        };

        using IConnection connection = factory.CreateConnection("flashsale-expiry-topology");
        using IModel channel = connection.CreateModel();

        // DLX đích. Fanout + durable = đúng shape MassTransit tự tạo cho ReceiveEndpoint
        // "order-expiry", nên declare lại là no-op thay vì precondition_failed.
        channel.ExchangeDeclare(
            ExpiryTopology.ExchangeName, ExchangeType.Fanout, durable: true, autoDelete: false);

        foreach ((string queue, int ttlMs) in ExpiryTopology.DelayQueues)
        {
            channel.ExchangeDeclare(queue, ExchangeType.Fanout, durable: true, autoDelete: false);

            channel.QueueDeclare(
                queue,
                durable: true,
                exclusive: false,
                autoDelete: false,
                arguments: new Dictionary<string, object>
                {
                    ["x-message-ttl"] = ttlMs,
                    ["x-dead-letter-exchange"] = ExpiryTopology.ExchangeName
                });

            channel.QueueBind(queue, queue, routingKey: string.Empty);
        }

        logger.LogInformation(
            "Expiry delay topology declared (raw AMQP, no receiver attached): {Queues} -> {Exchange}",
            string.Join(", ", ExpiryTopology.DelayQueues.Select(q => $"{q.Queue}({q.TtlMs}ms)")),
            ExpiryTopology.ExchangeName);
    }
}
