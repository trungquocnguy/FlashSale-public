using FlashSale.Application.Interfaces;
using FlashSale.Application.Messages;
using FlashSale.Application.Services;
using FlashSale.Application.Telemetry;
using FlashSale.Domain.Entities;
using FlashSale.Domain.Enums;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace FlashSale.Infrastructure.Messaging.Consumers;

/// <summary>
/// Xử lý OrderExpiryMessage (delayed message).
///
/// Logic (HLD Diagram 6):
///   - status = RESERVED  → CANCELLED + INCR stock + notify + check waitlist
///   - status = PAYING, not extended → extend (+2min) + re-enqueue + ACK
///   - status = PAYING, extended     → CANCELLED + INCR stock + notify
///   - status = CONFIRMED/CANCELLED  → no-op ACK (đã xử lý xong)
///
/// Idempotent theo orderId — replay an toàn.
/// </summary>
public class OrderExpiryConsumer(
    IOrderRepository orderRepository,
    ICampaignRepository campaignRepository,
    IStockService stockService,
    ISsePublisher ssePublisher,
    IExpirySchedulerService expiryScheduler,
    WaitlistService waitlistService,
    ILogger<OrderExpiryConsumer> logger) : IConsumer<OrderExpiryMessage>
{
    public async Task Consume(ConsumeContext<OrderExpiryMessage> context)
    {
        var msg = context.Message;

        var order = await orderRepository.GetByIdForUpdateAsync(msg.OrderId);
        if (order is null)
        {
            logger.LogWarning(
                "Order {OrderId} not found for expiry check — skipping",
                msg.OrderId);
            return;
        }

        switch (order.Status)
        {
            case OrderStatus.Confirmed:
            case OrderStatus.Cancelled:
                logger.LogInformation(
                    "Order {OrderId} already in final state {Status} — no-op",
                    order.Id, order.Status);
                return;
            case OrderStatus.Reserved:
                await CancelAndReleaseAsync(
                    order, "Payment window expired (5min, no payment initiated)", context.CancellationToken);
                break;
            case OrderStatus.Paying:
                if (order.TryExtend())
                {
                    // Lần đầu PAYING đến expiry — cho thêm 2 phút
                    await orderRepository.UpdateAsync(order);

                    await expiryScheduler.ScheduleAsync(new OrderExpiryMessage(
                    order.Id, order.CampaignId, order.UserId,
                    ReEnqueueCount: msg.ReEnqueueCount + 1,
                    ScheduledFor: DateTimeOffset.UtcNow.AddMinutes(2)));

                    logger.LogInformation(
                    "Order {OrderId} PAYING → extended +2min, re-scheduled",
                    order.Id);
                }
                else
                {
                    // Đã extend 1 lần rồi, lần này cancel
                    await CancelAndReleaseAsync(
                        order, "Payment timeout (7min max exceeded)", context.CancellationToken);
                }
                break;
        }
    }

    private async Task CancelAndReleaseAsync(
        Order order, string reason, CancellationToken cancellationToken)
    {
        var campaign = await campaignRepository.GetByIdAsync(order.CampaignId);
        if (campaign is null)
        {
            logger.LogError(
                "Campaign {CampaignId} missing for order {OrderId} expiry — skipping",
                order.CampaignId, order.Id);
            return;
        }

        // 1. UPDATE order → CANCELLED + INSERT transition (single tx)
        var transition = order.TransitionTo(OrderStatus.Cancelled, "expiry", reason);
        await orderRepository.ApplyTransitionAsync(order, transition);

        // 2. Release stock (Redis)
        // order.StockShardId, KHÔNG để service suy lại từ hash(userId): cross-shard fallback
        // (PRD DD-1) có thể đã trừ ở shard khác, và đường này chạy nhiều phút sau ở process
        // khác nên order là nguồn duy nhất biết shard nào thật sự bị trừ.
        await stockService.RollbackStockAsync(
            order.CampaignId, order.UserId, campaign.ShardCount, order.StockShardId);

        // 3. Notify user
        await ssePublisher.PublishAsync(order.UserId, new
        {
            @event = "order_expired",
            orderId = order.Id,
            reason
        }, cancellationToken);

        logger.LogInformation(
    "Order {OrderId} expired and stock released — reason: {Reason}",
    order.Id, reason);

        // 4. Check waitlist — dequeue next user nếu có (best-effort, giống PaymentProcessingService:
        // stock đã release và order đã CANCELLED xong, một lỗi ở bước notify không được lùi lại
        // hai bước trên hoặc làm message này retry).
        try
        {
            await waitlistService.TryDequeueAndNotifyAsync(order.CampaignId, cancellationToken);
        }
        catch (Exception ex)
        {
            FlashSaleMetrics.ErrorRate.Add(1,
                new KeyValuePair<string, object?>(FlashSaleMetrics.KindLabel, "waitlist_dequeue"));

            logger.LogWarning(ex, "Waitlist dequeue failed after order {OrderId} expiry", order.Id);
        }
    }
}