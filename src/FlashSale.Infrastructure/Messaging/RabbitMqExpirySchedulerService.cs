using FlashSale.Application.Interfaces;
using FlashSale.Application.Messages;
using MassTransit;

namespace FlashSale.Infrastructure.Messaging;

/// <summary>
/// Schedule expiry check qua delay queue TTL+DLX (design Decision 5 — không dùng plugin
/// <c>x-delayed-message</c>). Topology do <see cref="ExpiryTopologyDeclarer"/> khai báo
/// bằng raw AMQP (task 8.3).
///
/// <para>
/// <b>Địa chỉ gửi phải là <c>exchange:</c>, KHÔNG được là <c>queue:</c>.</b> Short address
/// <c>queue:{name}</c> của MassTransit tự khai báo lại queue đó — và khai báo KHÔNG kèm
/// argument nào. Ba delay queue này tồn tại với <c>x-message-ttl</c>, mà queue argument của
/// RabbitMQ là bất biến, nên declare "rỗng" đó bị broker từ chối:
/// <c>precondition_failed: inequivalent arg 'x-message-ttl' … received none but current is
/// the value '300000'</c>. MassTransit coi channel exception này là lỗi tạm thời và gửi lại
/// mãi, nên <c>ScheduleAsync</c> KHÔNG throw — nó treo.
/// </para>
///
/// <para>
/// Đã kiểm chứng trên broker thật (RabbitMQ 3.13, MassTransit 8.2.5): gửi vào
/// <c>exchange:{name}</c> đi qua đúng fanout exchange mà <c>ReceiveEndpoint</c> đã tạo, hết
/// TTL thì dead-letter sang <c>order-expiry</c> và consumer nhận sau ~6.06s với queue TTL 6s;
/// gửi vào <c>queue:{name}</c> trên cùng queue đó thì fail như trên. Chi tiết ở task 8.3 trong
/// <c>tasks.md</c>.
/// </para>
/// </summary>
public class RabbitMqExpirySchedulerService(ISendEndpointProvider sendEndpointProvider) : IExpirySchedulerService
{
    private const string _delay5MinQueue = "order-expiry-delay-5min";
    private const string _delay2MinQueue = "order-expiry-delay-2min";
    private const string _delayNowQueue = "order-expiry-delay-now";

    public async Task ScheduleAsync(OrderExpiryMessage message, CancellationToken cancellationToken = default)
    {
        string queueName = message.ReEnqueueCount == 0 ? _delay5MinQueue : _delay2MinQueue;

        if (message.ScheduledFor <= DateTimeOffset.UtcNow)
        {
            queueName = _delayNowQueue;
        }

        // exchange: chứ không phải queue: — xem doc-comment của class.
        var endpoint = await sendEndpointProvider.GetSendEndpoint(new Uri($"exchange:{queueName}"));
        await endpoint.Send(message, cancellationToken);
    }
}