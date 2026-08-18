using FlashSale.Application.Interfaces;
using FlashSale.Application.Messages;
using FlashSale.Application.Services;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace FlashSale.Infrastructure.Messaging.Consumers;

/// <summary>
/// Consume ProcessOrderMessage từ RabbitMQ.
/// Delegate business logic sang OrderProcessingService (tái sử dụng từ Phase 1A).
///
/// Idempotency guarantees:
///   - At-least-once delivery từ RabbitMQ (có thể receive cùng message 2 lần)
///   - OrderProcessingService check DB UNIQUE(user_id, campaign_id) → bắt duplicate
///   - Stock DECR atomic qua Lua — zero oversell
///
/// Failure handling:
///   - Consumer throw → MassTransit retry 3 lần (1s → 2s → 4s exponential)
///   - Sau 3 lần → message tự vào queue `process-order_error` (DLQ)
///   - Monitor DLQ qua RabbitMQ Management UI
public class OrderProcessingConsumer(
    OrderProcessingService orderProcessingService,
    IQueuePositionService queuePositionService,
    ILogger<OrderProcessingConsumer> logger) : IConsumer<ProcessOrderMessage>
{
    private readonly OrderProcessingService _orderProcessingService = orderProcessingService;
    private readonly IQueuePositionService _queuePositionService = queuePositionService;
    private readonly ILogger<OrderProcessingConsumer> _logger = logger;

    public async Task Consume(ConsumeContext<ProcessOrderMessage> context)
    // {
    //     _logger.LogWarning(
    //         "Order consumer attempt {RetryAttempt}. MessageId {MessageId}, CorrelationId {CorrelationId}",
    //         context.GetRetryAttempt(),
    //         context.MessageId,
    //         context.Message.CorrelationId);

    //     throw new NotImplementedException("Test retry");
    // }
    {
        var message = context.Message;
        var queueLag = DateTimeOffset.UtcNow - message.EnqueuedAt;

        _logger.LogInformation(
        "Consuming ProcessOrderMessage — CorrelationId {CorrelationId}, User {UserId}, Campaign {CampaignId}, QueueLagMs {QueueLagMs}",
        message.CorrelationId,
        message.UserId,
        message.CampaignId,
        queueLag.TotalMilliseconds);

        try
        {
            // Gọi service core logic — cùng method Phase 1A đã dùng
            var result = await _orderProcessingService.ProcessAsync(
                message.UserId,
                message.CampaignId);

            _logger.LogInformation(
                "Processed ProcessOrderMessage — CorrelationId {CorrelationId}, Status {Status}, OrderId {OrderId}",
                message.CorrelationId,
                result.Status,
                result.OrderId);

            // Nếu ProcessAsync throw → MassTransit catch + retry + eventually DLQ.
            // Nếu ProcessAsync return kết quả (reserved/sold_out/duplicate/not_found/rejected)
            //   → message đã xử lý xong, ACK tự động khi method return.
            //
            // CHÚ Ý: "sold_out" và "duplicate" là VALID outcomes — không retry chúng.
            //        Chỉ retry khi có exception (DB connection lost, Redis timeout, etc.)
        }
        finally
        {
            // Ticket counter: done PHẢI tăng trên MỌI đường ra — reserved, sold_out,
            // duplicate, not_found, rejected, và cả exception path. Đặt trong `finally`
            // để đây là bảo đảm cấu trúc, không phải 6 call site ai cũng có thể quên.
            // Bỏ sót một đường → done tụt sau seq vĩnh viễn → depth phình vô hạn →
            // QueueDepthMiddleware (task 5.5) reject traffic hợp lệ.
            //
            // Idempotent theo CorrelationId ở tầng Redis: MassTransit retry cùng delivery
            // và broker redeliver sau crash đều đi qua đây nhiều lần, nhưng chỉ đếm một lần.
            // MarkDoneAsync không bao giờ throw — lỗi counter không được biến một order
            // đã thành công thành retry.
            await _queuePositionService.MarkDoneAsync(
                message.CampaignId,
                message.CorrelationId,
                context.CancellationToken);
        }
    }
}