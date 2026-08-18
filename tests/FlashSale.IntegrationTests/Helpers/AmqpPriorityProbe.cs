using System.Text;
using FlashSale.Application.Messages;
using RabbitMQ.Client;

namespace FlashSale.IntegrationTests.Helpers;

/// <summary>
/// Queue tạm bind vào fanout exchange của <c>ProcessOrderMessage</c> để đọc thẳng
/// AMQP <c>BasicProperties.Priority</c>.
///
/// <para>
/// Vì sao cần: task 3.5 yêu cầu chứng minh priority set lúc publish SỐNG SÓT qua chặng
/// fanout exchange → priority queue, chứ không chỉ nằm trong payload JSON. MassTransit
/// không expose message property của message đã publish, nên phải đọc bằng AMQP thô.
/// </para>
///
/// <para>
/// Fanout nên broker gửi MỘT BẢN COPY cho mọi queue đang bind — probe không cướp message
/// của <c>order-processing</c>, consumer thật vẫn xử lý bình thường.
/// </para>
///
/// <para>
/// Queue của probe là <c>exclusive + autoDelete</c>: broker tự dọn khi connection đóng.
/// Test không bao giờ gọi <c>QueueDelete</c> — không có đường nào chạm tới queue khác.
/// </para>
/// </summary>
public sealed class AmqpPriorityProbe : IDisposable
{
    /// <summary>
    /// Exchange message-type do MassTransit tạo cho <see cref="ProcessOrderMessage"/>.
    /// Xác nhận trên broker thật: <c>rabbitmqctl list_exchanges</c> → fanout.
    /// </summary>
    public const string ProcessOrderExchange = "FlashSale.Application.Messages:ProcessOrderMessage";

    private readonly IConnection _connection;
    private readonly IModel _channel;

    public string QueueName { get; }

    public AmqpPriorityProbe(IConnection connection, string exchange = ProcessOrderExchange)
    {
        _connection = connection;
        _channel = connection.CreateModel();

        // Equivalent-declare: MassTransit đã tạo exchange này (durable fanout) lúc bus start,
        // khai báo lại với đúng tham số là no-op. Chỉ để test không phụ thuộc thứ tự khởi động.
        _channel.ExchangeDeclare(exchange, ExchangeType.Fanout, durable: true, autoDelete: false);

        QueueName = $"probe-priority-{Guid.NewGuid():N}";
        _channel.QueueDeclare(
            queue: QueueName,
            durable: false,
            exclusive: true,
            autoDelete: true,
            arguments: new Dictionary<string, object>
            {
                // Probe cũng phải là priority queue: mục tiêu là chứng minh property đi vào
                // đúng LOẠI queue mà production dùng (có x-max-priority), không phải queue thường.
                ["x-max-priority"] = (int)MessagePriority.MaxPriority
            });

        _channel.QueueBind(queue: QueueName, exchange: exchange, routingKey: string.Empty);
    }

    /// <summary>
    /// Poll <c>basic.get</c> tới khi có message hoặc hết timeout.
    /// </summary>
    /// <returns>
    /// Priority đọc từ AMQP property (null khi property không được set) + body thô;
    /// null nếu hết timeout mà không có message nào.
    /// </returns>
    public async Task<(byte? Priority, string Body)?> WaitForMessageAsync(TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var result = _channel.BasicGet(QueueName, autoAck: true);
            if (result is not null)
            {
                var props = result.BasicProperties;

                // IsPriorityPresent(): phân biệt "priority = 0" với "không set priority".
                // Publisher chủ động bỏ qua TrySetPriority khi priority = 0 nên normal
                // priority sẽ ra null, không phải 0.
                byte? priority = props.IsPriorityPresent() ? props.Priority : null;

                return (priority, Encoding.UTF8.GetString(result.Body.ToArray()));
            }

            await Task.Delay(100);
        }

        return null;
    }

    public void Dispose()
    {
        // Đóng channel + connection → queue exclusive biến mất theo. Không QueueDelete.
        _channel.Dispose();
        _connection.Dispose();
    }
}
