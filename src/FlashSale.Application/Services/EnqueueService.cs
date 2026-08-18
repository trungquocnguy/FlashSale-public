using FlashSale.Application.DTOs;
using FlashSale.Application.Interfaces;
using FlashSale.Application.Messages;
using Microsoft.Extensions.Logging;

namespace FlashSale.Application.Services;

public class EnqueueService(
    IMessagePublisher publishEndpoint,
    IQueuePositionService queuePositionService,
    IWhitelistService whitelistService,
    IQueueTokenService queueTokenService,
    IIdempotencyService idempotencyService,
    ILogger<EnqueueService> logger)
{
    private readonly IMessagePublisher _publishEndpoint = publishEndpoint;
    private readonly IQueuePositionService _queuePositionService = queuePositionService;
    private readonly IWhitelistService _whitelistService = whitelistService;
    private readonly IQueueTokenService _queueTokenService = queueTokenService;
    private readonly IIdempotencyService _idempotencyService = idempotencyService;
    private readonly ILogger<EnqueueService> _logger = logger;

    public async Task<QueueResponse> EnqueueAsync(
    Guid userId,
    Guid campaignId,
    CancellationToken cancellationToken = default)
    {
        var correlationId = Guid.NewGuid(); // Generate a new correlation ID for tracing

        // Cấp vé TRƯỚC khi publish: mọi message vào queue phải có vé, nếu không
        // consumer sẽ INCR done cho message không có seq tương ứng → done vượt seq
        // → depth = seq - done kẹp về 0 vĩnh viễn → load shedding không bao giờ kích hoạt.
        // Trả null khi Redis lỗi (best-effort) — lúc đó chỉ mất field position.
        var ticket = await _queuePositionService.ReserveTicketAsync(campaignId, cancellationToken);

        // Whitelist chọn PRIORITY, KHÔNG phải quyền vào cửa (PRD:550/:675, design.md Decision 1).
        // User không đăng ký trước vẫn được enqueue ở normal priority — không có 403 ở đây,
        // và cũng không được thêm ở bất kỳ đâu.
        bool isWhitelisted = false;
        try
        {
            isWhitelisted = await _whitelistService.IsWhitelistedAsync(
                campaignId, userId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // IWhitelistService cam kết không throw (RedisWhitelistService tự catch), nhưng
            // chốt lại ở đây để một implementation lỗi chỉ làm mất PRIORITY, chứ không làm
            // mất ĐƠN HÀNG: enqueue không được phụ thuộc vào Redis whitelist.
            // Cancellation thì vẫn cho nổi lên — client đã ngắt, không cần publish nữa.
            _logger.LogWarning(ex,
                "Whitelist lookup threw — degrading to normal priority. User {UserId}, Campaign {CampaignId}",
                userId, campaignId);
        }

        byte priority = isWhitelisted ? MessagePriority.High : MessagePriority.Normal;
        var enqueuedAt = DateTimeOffset.UtcNow;

        var message = new ProcessOrderMessage(
            CorrelationId: correlationId,
            CampaignId: campaignId,
            UserId: userId,
            EnqueuedAt: enqueuedAt,
            Priority: priority);

        _logger.LogInformation(
            "Publishing ProcessOrderMessage — CorrelationId {CorrelationId}, User {UserId}, Campaign {CampaignId}, Position {Position}, Whitelisted {Whitelisted}, Priority {Priority}",
            correlationId, userId, campaignId, ticket?.Position, isWhitelisted, priority);

        try
        {
            await _publishEndpoint.PublishAsync(message, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to publish message — CorrelationId {CorrelationId}, User {UserId}, Campaign {CampaignId}",
                correlationId, userId, campaignId);

            // Re-throw → GlobalExceptionHandler trả 500, IdempotencyMiddleware release lock
            throw;
        }

        // Lưu ticket cho duplicate request (task 11.10) — best-effort, cùng lý do như queueToken.
        // TTL 15 phút (order expiry window) + buffer để bao phủ thời gian user có thể retry.
        if (ticket?.Ticket is not null)
        {
            try
            {
                await _idempotencyService.StoreTicketAsync(
                    campaignId, userId, ticket.Ticket, TimeSpan.FromMinutes(20));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Failed to store ticket for duplicate handling — User {UserId}, Campaign {CampaignId}, Ticket {Ticket}",
                    userId, campaignId, ticket.Ticket);
            }
        }

        // queueToken phát SAU khi publish thành công: token là "capability đọc vị trí trong
        // hàng chờ của campaign này". Phát trước rồi publish fail sẽ trao cho client một
        // token trỏ vào một lần enqueue không tồn tại.
        //
        // Best-effort, KHÔNG throw — cùng lý do như ticket và whitelist, nhưng ở đây lý do
        // mạnh hơn: tới dòng này message ĐÃ nằm trong queue và Worker sẽ tạo order.
        // Để exception nổi lên sẽ trả 500 cho một request đã thành công — client tưởng
        // thất bại rồi retry, trong khi đơn vẫn đang được xử lý. Mất khả năng reconnect
        // là thiệt hại nhỏ hơn nhiều so với báo sai kết quả của một đơn đã nhận.
        //
        // Config sai (thiếu Jwt:Secret) KHÔNG rơi vào đây: JwtQueueTokenService đọc key
        // trong constructor nên nó chết ngay lúc resolve DI — loud, đúng chỗ, không phải
        // degrade âm thầm.
        string? queueToken = null;
        try
        {
            queueToken = _queueTokenService.Issue(userId, campaignId, enqueuedAt);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to issue queueToken after a successful publish — client loses SSE reconnect but keeps its order. CorrelationId {CorrelationId}, User {UserId}, Campaign {CampaignId}",
                correlationId, userId, campaignId);
        }

        return QueueResponse.Queued(correlationId, queueToken, ticket?.Position);
    }
}