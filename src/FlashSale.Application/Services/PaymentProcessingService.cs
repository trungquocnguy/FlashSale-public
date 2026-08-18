using FlashSale.Application.DTOs;
using FlashSale.Application.Interfaces;
using FlashSale.Domain.Entities;
using FlashSale.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace FlashSale.Application.Services;

/// <summary>
/// Xử lý kết quả từ PaymentService + SAGA compensation nếu fail.
///
/// SUCCESS path:
///   1. UPDATE order PAYING → CONFIRMED + INSERT order_transition
///   2. INSERT payment_log (Success)
///   3. Publish SSE "payment_confirmed"
///
/// FAIL path (SAGA compensation — order matters, HLD DD-2):
///   1. UPDATE order PAYING → CANCELLED + INSERT order_transition   [DB first]
///   2. INSERT payment_log (Failed/Timeout)
///   3. INCR stock shard (Redis release)                             [Redis second]
///   4. Publish SSE "payment_failed"
///   5. Dequeue waitlist (nếu có)
///
/// Tại sao DB first: nếu INCR stock trước rồi DB fail → stock released nhưng order vẫn PAYING
/// → user khác mua stock đó, sau đó order gốc timeout cũng lại INCR → oversell.
/// </summary>
public class PaymentProcessingService(
    IOrderRepository orderRepo,
    ICampaignRepository campaignRepo,
    IStockService stockService,
    IPaymentLogRepository paymentLogRepo,
    ISsePublisher ssePublisher,
    WaitlistService waitlistService,
    ILogger<PaymentProcessingService> logger)
{

    public async Task<PaymentOutcome> HandleResultAsync(Order order, PaymentRequest request, PaymentResult paymentResult, CancellationToken cancellationToken = default)
    {
        if (order.Status != OrderStatus.Paying){
            logger.LogWarning(
                "HandleResultAsync called on order {OrderId} in status {Status} — expected PAYING",
                order.Id, order.Status);
            
            return PaymentOutcome.Rejected($"Order is {order.Status}, cannot apply payment result");
        }

        var campaign = await campaignRepo.GetByIdAsync(order.CampaignId);
        if (campaign is null)
        {
            logger.LogError(
                "Campaign {CampaignId} missing during payment result — manual intervention required",
                order.CampaignId);
            return PaymentOutcome.Rejected("Campaign not found");
        }

        if (paymentResult.Success)
        {
            return await ConfirmAsync(order, request, paymentResult, cancellationToken);
        }

        return await CompensateAsync(order, campaign, request, paymentResult, cancellationToken);
    }

    private async Task<PaymentOutcome> ConfirmAsync(
        Order order, PaymentRequest request, PaymentResult result, CancellationToken cancellationToken)
    {
        var transition = order.TransitionTo(OrderStatus.Confirmed, "payment", "Gateway approved");
        await orderRepo.ApplyTransitionAsync(order, transition);

        var log = PaymentLog.Create(
            order.Id, request.AttemptNumber,
            PaymentAttemptStatus.Success, request.Amount,
            result.GatewayRef, AsJsonDocument(result.RawResponse));
        await paymentLogRepo.AddAsync(log);

        await ssePublisher.PublishAsync(order.UserId, new
        {
            @event = "payment_confirmed",
            orderId = order.Id,
            gatewayRef = result.GatewayRef
        }, cancellationToken);

        logger.LogInformation(
            "Order {OrderId} confirmed — GatewayRef {GatewayRef}",
            order.Id, result.GatewayRef);

        return PaymentOutcome.Succeeded("Payment confirmed");
    }

    private async Task<PaymentOutcome> CompensateAsync(
        Order order, Campaign campaign,
        PaymentRequest request, PaymentResult result, CancellationToken cancellationToken)
    {
        logger.LogWarning(
            "Starting SAGA compensation for Order {OrderId} — Reason: {Reason}",
            order.Id, result.ErrorMessage);

        // Step 1 + 2 (atomic in one tx): order → CANCELLED + payment_log insert
        var transition = order.TransitionTo(
            OrderStatus.Cancelled, "payment",
            $"SAGA: {result.Status} — {result.ErrorMessage}");
        await orderRepo.ApplyTransitionAsync(order, transition);

        var log = PaymentLog.Create(
            order.Id, request.AttemptNumber,
            result.Status, request.Amount,
            result.GatewayRef, AsJsonDocument(result.RawResponse ?? result.ErrorMessage));
        await paymentLogRepo.AddAsync(log, cancellationToken);

        // Step 3: release stock (Redis) — nếu fail, reconciliation sẽ detect + heal
        try
        {
            // order.StockShardId, KHÔNG để service suy lại từ hash(userId): cross-shard
            // fallback (PRD DD-1) có thể đã trừ ở shard khác, và payment fail chạy nhiều
            // phút sau khi enqueue nên order là nguồn duy nhất biết shard nào thật sự bị trừ.
            await stockService.RollbackStockAsync(
                order.CampaignId, order.UserId, campaign.ShardCount, order.StockShardId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "CRITICAL: stock rollback failed after order {OrderId} cancelled. " +
                "Reconciliation job will detect divergence.", order.Id);
        }

        // Step 4: notify user (best-effort)
        try
        {
            await ssePublisher.PublishAsync(order.UserId, new
            {
                @event = "payment_failed",
                orderId = order.Id,
                reason = result.ErrorMessage,
                status = result.Status.ToString()
            }, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "SSE notification failed for Order {OrderId}", order.Id);
        }

        // Step 5: give released stock to waitlist (best-effort)
        try
        {
            await waitlistService.TryDequeueAndNotifyAsync(order.CampaignId, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Waitlist dequeue failed after order {OrderId} cancellation", order.Id);
        }

        logger.LogInformation(
            "SAGA compensation completed for Order {OrderId} — 4 steps executed",
            order.Id);

        return PaymentOutcome.Compensated(result.ErrorMessage ?? "Payment failed");
    }

    /// <summary>
    /// Bảo đảm chuỗi ghi vào <c>payment_logs.gateway_response</c> là JSON hợp lệ.
    ///
    /// <para>
    /// Column đó là <c>jsonb</c> (<c>PaymentLogConfiguration.cs:41</c>), nhưng đường lỗi ghi
    /// <c>result.ErrorMessage</c> — text thuần như <c>"Gateway timeout (simulated)"</c>.
    /// Postgres từ chối với <c>invalid input syntax for type json</c>, INSERT fail, và vì nó
    /// nằm cùng transaction với SAGA compensation thì cả compensation throw: <c>/pay</c> trả
    /// <b>500</b> thay vì 504, và <c>payment_logs</c> KHÔNG có row nào — trong khi
    /// <c>HLD:773-785</c> yêu cầu mỗi attempt phải có một row.
    /// </para>
    ///
    /// <para>
    /// Chuỗi đã là JSON thì giữ nguyên (gateway thật trả JSON body); còn lại bọc thành
    /// <c>{"message": "..."}</c> để không mất thông tin chẩn đoán.
    /// </para>
    /// </summary>
    private static string? AsJsonDocument(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            using var _ = System.Text.Json.JsonDocument.Parse(raw);
            return raw;
        }
        catch (System.Text.Json.JsonException)
        {
            return System.Text.Json.JsonSerializer.Serialize(new { message = raw });
        }
    }
}