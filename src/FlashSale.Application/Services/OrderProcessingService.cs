using FlashSale.Application.DTOs;
using FlashSale.Application.Interfaces;
using FlashSale.Application.Messages;
using FlashSale.Application.Telemetry;
using FlashSale.Domain.Entities;
using Microsoft.Extensions.Logging;

namespace FlashSale.Application.Services;

/// <summary>
/// Core order processing logic. Dùng ở Phase 1 (API direct) và Phase 2 (Worker consume).
/// Phase 2 additions:
///   - Schedule delayed expiry check (5min) sau khi tạo order
///   - Publish SSE event "your_turn" → user nhận real-time
/// </summary>
public class OrderProcessingService(
    ICampaignRepository campaignRepo,
    IOrderRepository orderRepo,
    IStockService stockService,
    IExpirySchedulerService expiryScheduler,
    ISsePublisher ssePublisher,
    ILogger<OrderProcessingService> logger)
{
    private readonly ICampaignRepository _campaignRepo = campaignRepo;
    private readonly IOrderRepository _orderRepo = orderRepo;
    private readonly IStockService _stockService = stockService;
    private readonly IExpirySchedulerService _expiryScheduler = expiryScheduler;
    private readonly ISsePublisher _ssePublisher = ssePublisher;
    private readonly ILogger<OrderProcessingService> _logger = logger;

    // Create constructor with dependency injection for the above services
    public async Task<QueueResponse> ProcessAsync(Guid userId, Guid campaignId, bool fromWaitlist = false)
    {
        _logger.LogInformation(
            "Processing order — User {UserId}, Campaign {CampaignId}, FromWaitlist {FromWaitlist}",
            userId, campaignId, fromWaitlist);

        // 1. Check campaign exists + is active
        var campaign = await _campaignRepo.GetByIdAsync(campaignId);
        if (campaign is null)
        {
            return QueueResponse.NotFound("Campaign not found");
        }

        if (!campaign.IsActive())
        {
            return QueueResponse.Rejected($"Campaign is {campaign.Status}");
        }

        // 2. DB idempotency check — đã có order chưa?
        bool existingOrder = await _orderRepo.ExistsAsync(userId, campaignId);
        if (existingOrder)
        {
            _logger.LogInformation(
                "Duplicate order detected in DB — User {UserId}, Campaign {CampaignId}",
                userId, campaignId);
            return QueueResponse.Duplicate("Order already exists");
        }

        // 3. Stock decrement (Lua atomic)
        //
        // Span nghiệp vụ (task 9.4): ba `using var activity` trong method này là thứ cho một
        // trace trong Jaeger trả lời được "thời gian đi đâu" — auto-instrumentation chỉ thấy
        // một span consume duy nhất trùm cả ProcessAsync.
        //
        // `activity?.` ở mọi chỗ, không phải phòng thủ vô cớ: StartActivity trả null khi không
        // có listener nào (mọi unit test, và bất kỳ host chạy mà chưa gọi AddFlashSaleTelemetry),
        // nên đây là đường chạy bình thường chứ không phải trường hợp biên.
        StockDecrementResult stockResult;
        using (var stockActivity = OrderPipelineTelemetry.Source.StartActivity(
            OrderPipelineTelemetry.StockDecrementSpan))
        {
            stockActivity?.SetTag(OrderPipelineTelemetry.CampaignIdTag, campaignId);
            stockActivity?.SetTag(OrderPipelineTelemetry.ShardCountTag, campaign.ShardCount);

            stockResult = await _stockService.DecrementStockAsync(
                campaignId, userId, campaign.ShardCount);

            // Tag SAU khi gọi: đây là kết quả, và nó là lý do span này đáng tồn tại —
            // PRD DD-1 (shard imbalance) hiện ra ở đây thành decremented=false trong khi
            // remaining của shard khác vẫn > 0.
            stockActivity?.SetTag(OrderPipelineTelemetry.StockSuccessTag, stockResult.Success);
            stockActivity?.SetTag(OrderPipelineTelemetry.StockRemainingTag, stockResult.RemainingStock);
        }

        if (!stockResult.Success)
        {
            await _ssePublisher.PublishAsync(userId, new
            {
                @event = "sold_out",
                campaignId,
                message = "Campaign sold out"
            });

            FlashSaleMetrics.OrderRate.Add(1,
                new KeyValuePair<string, object?>(FlashSaleMetrics.CampaignLabel, campaignId.ToString()),
                new KeyValuePair<string, object?>(FlashSaleMetrics.OutcomeLabel, FlashSaleMetrics.OutcomeSoldOut));

            return QueueResponse.SoldOut("Campaign sold out");
        }

        // 4. Create order (INSERT DB)
        // Nếu fail → PHẢI rollback stock
        try
        {
            Order order;
            using (var createActivity = OrderPipelineTelemetry.Source.StartActivity(
                OrderPipelineTelemetry.CreateOrderSpan))
            {
                createActivity?.SetTag(OrderPipelineTelemetry.CampaignIdTag, campaignId);

                // stockShardId: shard THẬT vừa bị trừ, không phải shard suy từ hash — lưu vào
                // order để đường rollback ở process khác (OrderExpiryConsumer,
                // PaymentProcessingService) hoàn stock về đúng chỗ. Xem Order.StockShardId.
                order = Order.Create(
                    userId, campaignId, campaign.Price,
                    fromWaitlist: fromWaitlist,
                    stockShardId: stockResult.ShardId);
                await _orderRepo.CreateAsync(order);

                createActivity?.SetTag(OrderPipelineTelemetry.OrderIdTag, order.Id);

                _logger.LogInformation(
                    "Order created — OrderId {OrderId}, User {UserId}, Campaign {CampaignId}",
                    order.Id, userId, campaignId);
            }

            // Hai lệnh publish nằm CHUNG một span, đúng như manual đặt tên ("PublishEvents"):
            // cả hai là cùng một bước nghiệp vụ "thông báo ra ngoài sau khi order tồn tại", và
            // tách thành hai span sẽ làm waterfall nhiễu mà không thêm thông tin gì.
            using (var publishActivity = OrderPipelineTelemetry.Source.StartActivity(
                OrderPipelineTelemetry.PublishEventsSpan))
            {
                publishActivity?.SetTag(OrderPipelineTelemetry.CampaignIdTag, campaignId);
                publishActivity?.SetTag(OrderPipelineTelemetry.OrderIdTag, order.Id);
                publishActivity?.SetTag(OrderPipelineTelemetry.FromWaitlistTag, fromWaitlist);

                await _expiryScheduler.ScheduleAsync(new OrderExpiryMessage(
                    order.Id, campaignId, userId,
                    ReEnqueueCount: 0,
                    ScheduledFor: order.ExpiresAt));

                await _ssePublisher.PublishAsync(userId, new
                {
                    @event = "your_turn",
                    orderId = order.Id,
                    expiresAt = order.ExpiresAt
                });
            }

            FlashSaleMetrics.OrderRate.Add(1,
                new KeyValuePair<string, object?>(FlashSaleMetrics.CampaignLabel, campaignId.ToString()),
                new KeyValuePair<string, object?>(FlashSaleMetrics.OutcomeLabel, FlashSaleMetrics.OutcomeReserved));

            return QueueResponse.Reserved(order.Id, "Order created successfully");
        }
        catch (Exception ex) when (IsDuplicateKeyException(ex))
        {
            // Race condition: 2 messages slip through idempotency middleware,
            // cả 2 đi qua ExistsAsync trước khi ai kịp INSERT.
            // DB UNIQUE(user_id, campaign_id) bắt → rollback stock, return duplicate.
            FlashSaleMetrics.ErrorRate.Add(1,
                new KeyValuePair<string, object?>(FlashSaleMetrics.KindLabel, "duplicate_key"));

            _logger.LogWarning(
                "Concurrent duplicate detected by DB constraint — rolling back stock. User {UserId}, Campaign {CampaignId}",
                userId, campaignId);

            await _stockService.RollbackStockAsync(
                campaignId, userId, campaign.ShardCount, stockResult.ShardId);

            FlashSaleMetrics.OrderRate.Add(1,
                new KeyValuePair<string, object?>(FlashSaleMetrics.CampaignLabel, campaignId.ToString()),
                new KeyValuePair<string, object?>(FlashSaleMetrics.OutcomeLabel, FlashSaleMetrics.OutcomeDuplicate));

            return QueueResponse.Duplicate("Order already exists");
        }
        catch (Exception ex)
        {
            // DB write fail → rollback stock → re-throw.
            // Trong Phase 1A: middleware trả 500.
            // Trong Phase 1B: consumer catch → MassTransit retry (3 lần) → DLQ.
            FlashSaleMetrics.ErrorRate.Add(1,
                new KeyValuePair<string, object?>(FlashSaleMetrics.KindLabel, "db_write"));

            _logger.LogError(ex,
                "DB write failed — rolling back stock. User {UserId}, Campaign {CampaignId}",
                userId, campaignId);

            await _stockService.RollbackStockAsync(
                campaignId, userId, campaign.ShardCount, stockResult.ShardId);

            FlashSaleMetrics.OrderRate.Add(1,
                new KeyValuePair<string, object?>(FlashSaleMetrics.CampaignLabel, campaignId.ToString()),
                new KeyValuePair<string, object?>(FlashSaleMetrics.OutcomeLabel, FlashSaleMetrics.OutcomeFailure));

            throw; // Re-throw để middleware trả 500
        }
    }

    private static bool IsDuplicateKeyException(Exception ex)
    {
        // Npgsql: PostgresException có SqlState = "23505" (unique_violation).
        // Walk exception chain để bắt cả trường hợp wrapped trong DbUpdateException.
        var current = ex;
        while (current != null)
        {
            if (current.GetType().Name == "PostgresException"
                && current.Message.Contains("23505"))
            {
                return true;
            }
            current = current.InnerException;
        }
        return false;
    }
}
