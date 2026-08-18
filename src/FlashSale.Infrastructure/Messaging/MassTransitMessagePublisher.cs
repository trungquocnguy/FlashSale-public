using FlashSale.Application.Interfaces;
using FlashSale.Application.Messages;
using MassTransit;

namespace FlashSale.Infrastructure.Messaging;

public sealed class MassTransitMessagePublisher(IPublishEndpoint publishEndpoint) : IMessagePublisher
{
    private readonly IPublishEndpoint _publishEndpoint = publishEndpoint;

    public Task PublishAsync<TMessage>(TMessage message, CancellationToken cancellationToken = default)
        where TMessage : class
    {
        // Priority phải lên AMQP message property, không chỉ nằm trong payload JSON:
        // broker sắp thứ tự theo property, nó không đọc body. Thiếu bước này thì
        // x-max-priority trên queue (task 3.5) vô nghĩa — mọi message đều priority 0.
        if (message is IPrioritizedMessage prioritized && prioritized.Priority > 0)
        {
            byte priority = prioritized.Priority;

            // TrySetPriority, KHÔNG phải SetPriority: SetPriority throw khi transport
            // không phải RabbitMQ (in-memory bus trong test chẳng hạn). Priority là
            // tối ưu hoá, không phải điều kiện đúng đắn — không đáng làm publish fail.
            return _publishEndpoint.Publish(
                message,
                ctx => ctx.TrySetPriority(priority),
                cancellationToken);
        }

        return _publishEndpoint.Publish(message, cancellationToken);
    }
}
