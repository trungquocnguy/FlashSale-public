using FlashSale.Application.Messages;

namespace FlashSale.Application.Interfaces;

/// <summary>
/// Abstraction để OrderProcessingService không cần reference trực tiếp MassTransit.
/// Implementation (Infrastructure) publish delayed message vào RabbitMQ.
/// </summary>
public interface IExpirySchedulerService
{
    Task ScheduleAsync(OrderExpiryMessage message, CancellationToken cancellationToken = default);
}