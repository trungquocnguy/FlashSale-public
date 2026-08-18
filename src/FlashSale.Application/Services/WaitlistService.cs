using FlashSale.Application.DTOs;
using FlashSale.Application.Interfaces;
using FlashSale.Application.Messages;
using FlashSale.Domain.Entities;
using FlashSale.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace FlashSale.Application.Services;

/// <summary>
/// Waitlist: opt-in khi bị từ chối, và dequeue FIFO khi stock được nhả ra
/// (order expiry — <c>OrderExpiryConsumer</c>, hoặc payment fail — <c>PaymentProcessingService</c>).
///
/// <para>
/// Cap 3 vòng offer/user là luật của <see cref="Waitlist"/> (<c>MaxRounds</c>,
/// <c>CanBeNotified</c>, <c>MarkNotified</c>) — service KHÔNG tự đếm lại, vì hai nơi cùng
/// giữ một con số sẽ trôi khỏi nhau. Repository cũng lọc <c>round_count &lt; 3</c> ngay trong
/// câu claim, nên entry hết vòng không bao giờ tới được đây.
/// </para>
/// </summary>
public class WaitlistService(
    IWaitlistRepository waitlistRepo,
    ICampaignRepository campaignRepo,
    IMessagePublisher publisher,
    ISsePublisher ssePublisher,
    IStockService stockService,
    ILogger<WaitlistService> logger)
{
    /// <summary>
    /// Hạn thanh toán báo cho user trong <c>waitlist_offer</c>: khớp với cửa sổ 5 phút mà
    /// <see cref="Order.Create"/> đặt vào <c>ExpiresAt</c>. Nói một con số khác ở đây sẽ
    /// khiến user tin vào deadline không đúng cái mà expiry consumer thực thi.
    /// </summary>
    public const int OfferDeadlineSeconds = 300;

    /// <summary>
    /// Actor ghi vào <c>campaign_transitions</c> cho transition ENDED do waitlist drain
    /// (PRD P1-11 yêu cầu biết "ai" — đây là transition của hệ thống, không của người).
    /// </summary>
    private const string DrainedActor = "waitlist:drained";

    /// <summary>
    /// Opt-in vào waitlist. Idempotent theo (userId, campaignId) — gọi lại KHÔNG tạo entry
    /// thứ hai, trả về vị trí hiện tại (task 6.4).
    /// </summary>
    public async Task<int> EnrollAsync(
        Guid userId, Guid campaignId, CancellationToken cancellationToken = default)
    {
        if (await waitlistRepo.ExistsAsync(userId, campaignId, cancellationToken))
        {
            logger.LogInformation(
                "Waitlist opt-in already present — User {UserId}, Campaign {CampaignId}",
                userId, campaignId);

            return await waitlistRepo.GetPositionAsync(userId, campaignId, cancellationToken);
        }

        await waitlistRepo.AddAsync(Waitlist.Create(userId, campaignId), cancellationToken);

        logger.LogInformation(
            "User {UserId} enrolled in waitlist for Campaign {CampaignId}",
            userId, campaignId);

        return await waitlistRepo.GetPositionAsync(userId, campaignId, cancellationToken);
    }

    /// <summary>
    /// Gọi sau khi stock được nhả (order expired / payment failed): claim entry FIFO cũ nhất
    /// còn được offer, <c>MarkNotified()</c>, publish <see cref="ProcessOrderMessage"/> ở
    /// HIGH priority với <c>FromWaitlist = true</c>, và bắn SSE <c>waitlist_offer</c>.
    ///
    /// <para>
    /// Không claim được ai → thử kết thúc campaign (<see cref="MaybeEndCampaignAsync"/>).
    /// </para>
    /// </summary>
    public async Task TryDequeueAndNotifyAsync(
        Guid campaignId, CancellationToken cancellationToken = default)
    {
        var entry = await waitlistRepo.TryClaimNextAsync(campaignId, cancellationToken);
        if (entry is null)
        {
            await MaybeEndCampaignAsync(campaignId, cancellationToken);
            return;
        }

        // MarkNotified tăng RoundCount và tự set Expired khi chạm MaxRounds — cap 3 vòng
        // được thực thi trong domain, không phải ở đây.
        entry.MarkNotified();
        await waitlistRepo.UpdateAsync(entry, cancellationToken);

        // HIGH priority + FromWaitlist: user này đã chờ một lượt, không được xếp lại sau
        // dòng người mới đến (PRD P1-3/P1-9). Priority đi lên AMQP property qua
        // MassTransitMessagePublisher.TrySetPriority.
        var message = new ProcessOrderMessage(
            CorrelationId: Guid.NewGuid(),
            CampaignId: campaignId,
            UserId: entry.UserId,
            EnqueuedAt: DateTimeOffset.UtcNow,
            Priority: MessagePriority.High,
            FromWaitlist: true);

        await publisher.PublishAsync(message, cancellationToken);

        // SSE là kênh DUY NHẤT nói cho user biết họ được gọi lại — inline @event theo đúng
        // convention các publisher hiện có (PaymentProcessingService, OrderExpiryConsumer).
        await ssePublisher.PublishAsync(entry.UserId, new
        {
            @event = SseEventTypes.WaitlistOffer,
            campaignId,
            round = entry.RoundCount,
            deadlineSeconds = OfferDeadlineSeconds
        }, cancellationToken);

        logger.LogInformation(
            "Waitlist entry {EntryId} notified — User {UserId}, Round {Round}/{MaxRounds}, Campaign {CampaignId}",
            entry.Id, entry.UserId, entry.RoundCount, Waitlist.MaxRounds, campaignId);
    }

    /// <summary>
    /// Campaign → ENDED CHỈ KHI cả hai điều kiện đúng: không còn entry <c>WAITING</c>
    /// <b>VÀ</b> campaign đã <c>SOLD_OUT</c> (spec waitlist-management, HLD:1060-1062).
    ///
    /// <para>
    /// Bỏ nửa điều kiện <c>SOLD_OUT</c> sẽ kết thúc một campaign ĐANG BÁN chỉ vì waitlist
    /// tình cờ rỗng — waitlist rỗng là trạng thái bình thường của gần như mọi campaign
    /// trước khi hết hàng.
    /// </para>
    ///
    /// <para>
    /// Ghi audit row + status trong cùng transaction qua
    /// <c>ICampaignRepository.ApplyTransitionAsync</c> (task 2.6), rồi mới set Redis
    /// <c>campaign:{id}:status</c>. Thứ tự đó có chủ đích: DB là nguồn sự thật, Redis là
    /// cache cho middleware đọc nhanh. Set cache trước rồi DB fail sẽ để lại một campaign
    /// "ENDED" trong cache mà DB vẫn SOLD_OUT.
    /// </para>
    /// </summary>
    private async Task MaybeEndCampaignAsync(Guid campaignId, CancellationToken cancellationToken)
    {
        int waiting = await waitlistRepo.CountWaitingAsync(campaignId, cancellationToken);
        if (waiting > 0)
        {
            logger.LogDebug(
                "Campaign {CampaignId} not ended — {Waiting} waitlist entries still WAITING",
                campaignId, waiting);
            return;
        }

        var campaign = await campaignRepo.GetByIdAsync(campaignId);
        if (campaign is null)
        {
            logger.LogWarning("Campaign {CampaignId} not found while checking end condition", campaignId);
            return;
        }

        if (campaign.Status != CampaignStatus.SoldOut)
        {
            // Đây là nhánh mà spec waitlist-management gọi tên tường minh: waitlist rỗng
            // nhưng campaign vẫn ACTIVE → KHÔNG đổi status, KHÔNG ghi audit row.
            logger.LogDebug(
                "Campaign {CampaignId} waitlist drained but status is {Status} (not SOLD_OUT) — leaving unchanged",
                campaignId, campaign.Status);
            return;
        }

        // Campaign.End() vừa validate transition vừa trả audit row (task 11.2/11.3).
        var transition = campaign.End(DrainedActor, "Waitlist drained and stock sold out");
        await campaignRepo.ApplyTransitionAsync(campaignId, transition, cancellationToken);

        await stockService.SetCampaignStatusAsync(campaignId, CampaignStatus.Ended, cancellationToken);

        logger.LogInformation(
            "Campaign {CampaignId} ENDED — waitlist drained and campaign was SOLD_OUT",
            campaignId);
    }
}
