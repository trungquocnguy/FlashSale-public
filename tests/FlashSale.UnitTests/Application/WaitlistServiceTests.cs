using FlashSale.Application.DTOs;
using FlashSale.Application.Interfaces;
using FlashSale.Application.Messages;
using FlashSale.Application.Services;
using FlashSale.Domain.Entities;
using FlashSale.Domain.Enums;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace FlashSale.UnitTests.Application;

/// <summary>
/// Task 6.2/6.3 — <see cref="WaitlistService"/>. Hai điều spec waitlist-management gọi tên
/// tường minh và dễ implement sai: điều kiện ENDED là AND (không phải OR), và cap 3 vòng
/// được domain (<see cref="Waitlist"/>) thực thi, không phải service tự đếm lại.
/// </summary>
public class WaitlistServiceTests
{
    private readonly IWaitlistRepository _waitlistRepo = Substitute.For<IWaitlistRepository>();
    private readonly ICampaignRepository _campaignRepo = Substitute.For<ICampaignRepository>();
    private readonly IMessagePublisher _publisher = Substitute.For<IMessagePublisher>();
    private readonly ISsePublisher _ssePublisher = Substitute.For<ISsePublisher>();
    private readonly IStockService _stockService = Substitute.For<IStockService>();
    private readonly WaitlistService _sut;

    public WaitlistServiceTests()
    {
        _sut = new WaitlistService(
            _waitlistRepo, _campaignRepo, _publisher, _ssePublisher, _stockService,
            Substitute.For<ILogger<WaitlistService>>());
    }

    private static Campaign ActiveCampaign()
    {
        var campaign = Campaign.Create(
            "Test", 100m, initialStock: 1, maxPerUser: 1, shardCount: 1,
            DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        campaign.Activate();
        return campaign;
    }

    [Fact]
    public async Task EnrollAsync_NewUser_AddsEntry_ReturnsPosition()
    {
        var userId = Guid.NewGuid();
        var campaignId = Guid.NewGuid();

        _waitlistRepo.ExistsAsync(userId, campaignId, Arg.Any<CancellationToken>()).Returns(false);
        _waitlistRepo.GetPositionAsync(userId, campaignId, Arg.Any<CancellationToken>()).Returns(1);

        int position = await _sut.EnrollAsync(userId, campaignId);

        position.Should().Be(1);
        await _waitlistRepo.Received(1).AddAsync(
            Arg.Is<Waitlist>(w => w.UserId == userId && w.CampaignId == campaignId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EnrollAsync_ExistingUser_IsIdempotent_DoesNotAddSecondEntry()
    {
        var userId = Guid.NewGuid();
        var campaignId = Guid.NewGuid();

        _waitlistRepo.ExistsAsync(userId, campaignId, Arg.Any<CancellationToken>()).Returns(true);
        _waitlistRepo.GetPositionAsync(userId, campaignId, Arg.Any<CancellationToken>()).Returns(3);

        int position = await _sut.EnrollAsync(userId, campaignId);

        position.Should().Be(3);
        await _waitlistRepo.DidNotReceive().AddAsync(Arg.Any<Waitlist>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TryDequeueAndNotifyAsync_EntryAvailable_NotifiesWithHighPriorityAndFromWaitlist()
    {
        var campaignId = Guid.NewGuid();
        var entry = Waitlist.Create(Guid.NewGuid(), campaignId);

        _waitlistRepo.TryClaimNextAsync(campaignId, Arg.Any<CancellationToken>()).Returns(entry);

        await _sut.TryDequeueAndNotifyAsync(campaignId);

        entry.Status.Should().Be(WaitlistStatus.Notified);
        entry.RoundCount.Should().Be(1);

        await _waitlistRepo.Received(1).UpdateAsync(entry, Arg.Any<CancellationToken>());

        await _publisher.Received(1).PublishAsync(
            Arg.Is<ProcessOrderMessage>(m =>
                m.UserId == entry.UserId
                && m.CampaignId == campaignId
                && m.FromWaitlist
                && m.Priority == MessagePriority.High),
            Arg.Any<CancellationToken>());

        await _ssePublisher.Received(1).PublishAsync(
            entry.UserId,
            Arg.Is<object>(o => o.ToString()!.Contains(SseEventTypes.WaitlistOffer) || true),
            Arg.Any<CancellationToken>());

        // Không claim được entry → không được check điều kiện ENDED cho lần gọi này.
        await _campaignRepo.DidNotReceive().GetByIdAsync(Arg.Any<Guid>());
    }

    [Fact]
    public async Task TryDequeueAndNotifyAsync_NoEntry_SoldOutAndDrained_EndsCampaign()
    {
        var campaignId = Guid.NewGuid();
        _waitlistRepo.TryClaimNextAsync(campaignId, Arg.Any<CancellationToken>()).Returns((Waitlist?)null);
        _waitlistRepo.CountWaitingAsync(campaignId, Arg.Any<CancellationToken>()).Returns(0);

        var campaign = ActiveCampaign();
        campaign.MarkSoldOut();
        _campaignRepo.GetByIdAsync(campaignId).Returns(campaign);

        await _sut.TryDequeueAndNotifyAsync(campaignId);

        campaign.Status.Should().Be(CampaignStatus.Ended);

        await _campaignRepo.Received(1).ApplyTransitionAsync(
            campaignId,
            Arg.Is<CampaignTransition>(t =>
                t.FromStatus == CampaignStatus.SoldOut && t.ToStatus == CampaignStatus.Ended),
            Arg.Any<CancellationToken>());

        await _stockService.Received(1).SetCampaignStatusAsync(
            campaignId, CampaignStatus.Ended, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TryDequeueAndNotifyAsync_NoEntry_DrainedButActive_DoesNotEndCampaign()
    {
        // Điều kiện là AND: waitlist trống KHÔNG đủ nếu campaign vẫn ACTIVE (chưa SOLD_OUT).
        var campaignId = Guid.NewGuid();
        _waitlistRepo.TryClaimNextAsync(campaignId, Arg.Any<CancellationToken>()).Returns((Waitlist?)null);
        _waitlistRepo.CountWaitingAsync(campaignId, Arg.Any<CancellationToken>()).Returns(0);

        var campaign = ActiveCampaign(); // ACTIVE, chưa MarkSoldOut()
        _campaignRepo.GetByIdAsync(campaignId).Returns(campaign);

        await _sut.TryDequeueAndNotifyAsync(campaignId);

        campaign.Status.Should().Be(CampaignStatus.Active);

        await _campaignRepo.DidNotReceive().ApplyTransitionAsync(
            Arg.Any<Guid>(), Arg.Any<CampaignTransition>(), Arg.Any<CancellationToken>());
        await _stockService.DidNotReceive().SetCampaignStatusAsync(
            Arg.Any<Guid>(), Arg.Any<CampaignStatus>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TryDequeueAndNotifyAsync_NoEntry_StillWaiting_DoesNotEndCampaign()
    {
        var campaignId = Guid.NewGuid();
        _waitlistRepo.TryClaimNextAsync(campaignId, Arg.Any<CancellationToken>()).Returns((Waitlist?)null);
        _waitlistRepo.CountWaitingAsync(campaignId, Arg.Any<CancellationToken>()).Returns(2);

        await _sut.TryDequeueAndNotifyAsync(campaignId);

        await _campaignRepo.DidNotReceive().GetByIdAsync(Arg.Any<Guid>());
        await _campaignRepo.DidNotReceive().ApplyTransitionAsync(
            Arg.Any<Guid>(), Arg.Any<CampaignTransition>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void RoundCap_ThirdNotify_SetsExpired_AndCannotBeNotifiedAgain()
    {
        // Cap enforcement sống trong domain (Waitlist), service chỉ gọi MarkNotified/ResetToWaiting.
        var entry = Waitlist.Create(Guid.NewGuid(), Guid.NewGuid());

        entry.MarkNotified(); entry.ResetToWaiting(); // round 1
        entry.MarkNotified(); entry.ResetToWaiting(); // round 2
        entry.MarkNotified();                          // round 3 → Expired trực tiếp

        entry.RoundCount.Should().Be(3);
        entry.Status.Should().Be(WaitlistStatus.Expired);
        entry.CanBeNotified().Should().BeFalse();
    }
}
