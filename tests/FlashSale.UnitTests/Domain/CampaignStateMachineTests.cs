using FlashSale.Domain.Entities;
using FlashSale.Domain.Enums;
using FlashSale.Domain.Exceptions;
using FluentAssertions;

namespace FlashSale.UnitTests.Domain;

/// <summary>
/// Task 11.2 — state machine 7 trạng thái của <see cref="Campaign"/> (PRD P1-11).
///
/// <para>
/// Mỗi test khẳng định một điều mà việc "đổi status trực tiếp" sẽ không đảm bảo: transition
/// sai PHẢI throw và KHÔNG được để lại status nửa vời, PAUSED phải quay lại được ACTIVE,
/// CANCELLED/ENDED là điểm cuối, và mỗi transition hợp lệ phải trả về audit row đủ dữ liệu
/// cho <c>campaign_transitions</c> (task 11.3).
/// </para>
/// </summary>
public class CampaignStateMachineTests
{
    private static Campaign NewCampaign() => Campaign.Create(
        "State machine test",
        999m,
        initialStock: 100,
        maxPerUser: 1,
        shardCount: 4,
        startsAt: DateTimeOffset.UtcNow.AddHours(-1),
        endsAt: DateTimeOffset.UtcNow.AddHours(1));

    [Fact]
    public void FullHappyPath_Scheduled_Ready_Active_SoldOut_Ended()
    {
        var campaign = NewCampaign();
        campaign.Status.Should().Be(CampaignStatus.Scheduled);

        campaign.MarkReady();
        campaign.Status.Should().Be(CampaignStatus.Ready);

        campaign.Activate();
        campaign.Status.Should().Be(CampaignStatus.Active);

        campaign.MarkSoldOut();
        campaign.Status.Should().Be(CampaignStatus.SoldOut);

        campaign.End();
        campaign.Status.Should().Be(CampaignStatus.Ended);
    }

    [Fact]
    public void InvalidTransition_Throws_AndLeavesStatusUnchanged()
    {
        var campaign = NewCampaign();

        // SCHEDULED → SOLD_OUT: đúng ví dụ spec campaign-lifecycle nêu tên.
        var act = () => campaign.MarkSoldOut();

        act.Should().Throw<DomainException>()
            .WithMessage("*Invalid transition from Scheduled to SoldOut*");

        // Nửa sau của yêu cầu, và là nửa dễ bị bỏ: status KHÔNG được nhích.
        campaign.Status.Should().Be(CampaignStatus.Scheduled);
    }

    [Fact]
    public void PauseAndResume_BothStepsRecorded()
    {
        var campaign = NewCampaign();
        campaign.Activate();

        var pause = campaign.Pause("admin:oncall", "Giá sai, tạm dừng để sửa");
        campaign.Status.Should().Be(CampaignStatus.Paused);
        pause.FromStatus.Should().Be(CampaignStatus.Active);
        pause.ToStatus.Should().Be(CampaignStatus.Paused);
        pause.TriggeredBy.Should().Be("admin:oncall");
        pause.Reason.Should().Be("Giá sai, tạm dừng để sửa");

        // PAUSED phải quay lại được ACTIVE — nếu không, emergency pause (PRD:211) là cửa một chiều.
        var resume = campaign.Activate("admin:oncall", "Đã sửa giá");
        campaign.Status.Should().Be(CampaignStatus.Active);
        resume.FromStatus.Should().Be(CampaignStatus.Paused);
        resume.ToStatus.Should().Be(CampaignStatus.Active);
    }

    [Fact]
    public void Cancelled_IsTerminal()
    {
        var campaign = NewCampaign();
        campaign.Activate();
        campaign.Cancel("admin:oncall", "Nhà cung cấp huỷ hàng");

        campaign.Status.Should().Be(CampaignStatus.Cancelled);

        foreach (var target in Enum.GetValues<CampaignStatus>())
        {
            campaign.CanTransitionTo(target).Should().BeFalse(
                "CANCELLED là terminal, không transition sang {0} được", target);
        }

        var act = () => campaign.Activate();
        act.Should().Throw<DomainException>();
        campaign.Status.Should().Be(CampaignStatus.Cancelled);
    }

    [Fact]
    public void Ended_IsTerminal()
    {
        var campaign = NewCampaign();
        campaign.Activate();
        campaign.End(reason: "Hết giờ bán");

        foreach (var target in Enum.GetValues<CampaignStatus>())
        {
            campaign.CanTransitionTo(target).Should().BeFalse(
                "ENDED là terminal, không transition sang {0} được", target);
        }
    }

    [Fact]
    public void TransitionTo_ReturnsAuditRow_WithFromStatusAndActor()
    {
        var campaign = NewCampaign();
        campaign.Activate();

        var transition = campaign.MarkSoldOut("worker:sold-out", "Hết shard cuối");

        transition.CampaignId.Should().Be(campaign.Id);
        transition.FromStatus.Should().Be(CampaignStatus.Active);
        transition.ToStatus.Should().Be(CampaignStatus.SoldOut);
        transition.TriggeredBy.Should().Be("worker:sold-out");
        transition.Reason.Should().Be("Hết shard cuối");
        transition.CreatedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void TransitionTo_WithBlankActor_Throws()
    {
        // Audit row không có actor thì không trả lời được "ai đổi" — vô dụng đúng nửa yêu cầu P1-11.
        var campaign = NewCampaign();

        var act = () => campaign.Activate(triggeredBy: "  ");

        act.Should().Throw<DomainException>().WithMessage("*TriggeredBy*");
        campaign.Status.Should().Be(CampaignStatus.Scheduled);
    }

    [Theory]
    // Từ SCHEDULED
    [InlineData(CampaignStatus.Scheduled, CampaignStatus.Ready, true)]
    [InlineData(CampaignStatus.Scheduled, CampaignStatus.Active, true)]
    [InlineData(CampaignStatus.Scheduled, CampaignStatus.Cancelled, true)]
    [InlineData(CampaignStatus.Scheduled, CampaignStatus.SoldOut, false)]
    [InlineData(CampaignStatus.Scheduled, CampaignStatus.Ended, false)]
    [InlineData(CampaignStatus.Scheduled, CampaignStatus.Paused, false)]
    // Từ READY
    [InlineData(CampaignStatus.Ready, CampaignStatus.Active, true)]
    [InlineData(CampaignStatus.Ready, CampaignStatus.Cancelled, true)]
    [InlineData(CampaignStatus.Ready, CampaignStatus.SoldOut, false)]
    // Từ ACTIVE
    [InlineData(CampaignStatus.Active, CampaignStatus.SoldOut, true)]
    [InlineData(CampaignStatus.Active, CampaignStatus.Ended, true)]
    [InlineData(CampaignStatus.Active, CampaignStatus.Paused, true)]
    [InlineData(CampaignStatus.Active, CampaignStatus.Cancelled, true)]
    [InlineData(CampaignStatus.Active, CampaignStatus.Ready, false)]
    // Từ SOLD_OUT
    [InlineData(CampaignStatus.SoldOut, CampaignStatus.Ended, true)]
    [InlineData(CampaignStatus.SoldOut, CampaignStatus.Cancelled, true)]
    [InlineData(CampaignStatus.SoldOut, CampaignStatus.Active, false)]
    // Từ PAUSED
    [InlineData(CampaignStatus.Paused, CampaignStatus.Active, true)]
    [InlineData(CampaignStatus.Paused, CampaignStatus.Ended, true)]
    [InlineData(CampaignStatus.Paused, CampaignStatus.Cancelled, true)]
    [InlineData(CampaignStatus.Paused, CampaignStatus.SoldOut, false)]
    public void CanTransitionTo_MatchesStateMachine(
        CampaignStatus from, CampaignStatus to, bool expected)
    {
        var campaign = DriveTo(from);

        campaign.CanTransitionTo(to).Should().Be(expected);
    }

    /// <summary>
    /// Đưa campaign tới <paramref name="target"/> bằng chính state machine, không set status
    /// qua reflection: nếu đường đi hợp lệ tới một state không tồn tại thì test phải fail ở
    /// đây, chứ không phải giả lập được mọi state rồi kết luận sai về machine.
    /// </summary>
    private static Campaign DriveTo(CampaignStatus target)
    {
        var campaign = NewCampaign();

        switch (target)
        {
            case CampaignStatus.Scheduled:
                break;
            case CampaignStatus.Ready:
                campaign.MarkReady();
                break;
            case CampaignStatus.Active:
                campaign.Activate();
                break;
            case CampaignStatus.SoldOut:
                campaign.Activate();
                campaign.MarkSoldOut();
                break;
            case CampaignStatus.Paused:
                campaign.Activate();
                campaign.Pause();
                break;
            case CampaignStatus.Ended:
                campaign.Activate();
                campaign.End();
                break;
            case CampaignStatus.Cancelled:
                campaign.Cancel();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(target), target, "Unhandled state");
        }

        campaign.Status.Should().Be(target);
        return campaign;
    }
}
