using FlashSale.Domain.Entities;
using FlashSale.Domain.Enums;
using FlashSale.Domain.Exceptions;
using FluentAssertions;

namespace FlashSale.UnitTests.Domain;

public class CampaignTests
{
    [Fact]
    public void Create_WithValidInput_ReturnsCampaignWithScheduledStatus()
    {
        var campaign = Campaign.Create(
            "Flash Sale iPhone",
            999.00m,
            initialStock: 100,
            maxPerUser: 1,
            shardCount: 4,
            startsAt: DateTime.UtcNow.AddHours(1),
            endsAt: DateTime.UtcNow.AddHours(2));

        campaign.Id.Should().NotBeEmpty();
        campaign.Status.Should().Be(CampaignStatus.Scheduled);
        campaign.Price.Should().Be(999.00m);
        campaign.InitialStock.Should().Be(100);
    }

    [Fact]
    public void Create_WithEmptyName_ThrowsDomainException()
    {
        var act = () => Campaign.Create(
            "",
            999.00m,
            initialStock: 100,
            maxPerUser: 1,
            shardCount: 4,
            startsAt: DateTime.UtcNow.AddHours(1),
            endsAt: DateTime.UtcNow.AddHours(2));

        act.Should().Throw<DomainException>()
            .WithMessage("*name*");
    }

    [Fact]
    public void Create_WithNegativePrice_ThrowsDomainException()
    {
        var act = () => Campaign.Create(
            "Test",
            -100m,
            initialStock: 100,
            maxPerUser: 1,
            shardCount: 4,
            startsAt: DateTime.UtcNow.AddHours(1),
            endsAt: DateTime.UtcNow.AddHours(2));

        act.Should().Throw<DomainException>()
            .WithMessage("*Price*");
    }

    [Fact]
    public void Create_WithEndBeforeStart_ThrowsDomainException()
    {
        var act = () => Campaign.Create(
            "Test",
            999m,
            initialStock: 100,
            maxPerUser: 1,
            shardCount: 4,
            startsAt: DateTime.UtcNow.AddHours(2),
            endsAt: DateTime.UtcNow.AddHours(1));

        act.Should().Throw<DomainException>()
            .WithMessage("*EndsAt*");
    }

    [Fact]
    public void IsActive_WhenActiveAndWithinTimeWindow_ReturnsTrue()
    {
        var campaign = Campaign.Create(
            "Test",
            999m,
            initialStock: 100,
            maxPerUser: 1,
            shardCount: 4,
            startsAt: DateTime.UtcNow.AddHours(-1),
            endsAt: DateTime.UtcNow.AddHours(1));

        campaign.Activate();

        campaign.IsActive().Should().BeTrue();
    }

    [Fact]
    public void IsActive_WhenScheduled_ReturnsFalse()
    {
        var campaign = Campaign.Create(
            "Test",
            999m,
            initialStock: 100,
            maxPerUser: 1,
            shardCount: 4,
            startsAt: DateTime.UtcNow.AddHours(-1),
            endsAt: DateTime.UtcNow.AddHours(1));

        // Không gọi Activate() → vẫn Scheduled
        campaign.IsActive().Should().BeFalse();
    }

    [Fact]
    public void IsActive_WhenActiveButExpired_ReturnsFalse()
    {
        var campaign = Campaign.Create(
            "Test",
            999m,
            initialStock: 100,
            maxPerUser: 1,
            shardCount: 4,
            startsAt: DateTime.UtcNow.AddHours(-2),
            endsAt: DateTime.UtcNow.AddHours(-1));

        // Campaign đã kết thúc rồi nhưng status vẫn Active
        // IsActive() check cả thời gian
        campaign.IsActive(DateTimeOffset.UtcNow).Should().BeFalse();
    }

    [Fact]
    public void Activate_WhenScheduled_ChangesStatusToActive()
    {
        var campaign = Campaign.Create(
            "Test",
            999m,
            initialStock: 100,
            maxPerUser: 1,
            shardCount: 4,
            startsAt: DateTime.UtcNow.AddHours(1),
            endsAt: DateTime.UtcNow.AddHours(2));

        campaign.Activate();

        campaign.Status.Should().Be(CampaignStatus.Active);
    }

    [Fact]
    public void Activate_WhenAlreadyActive_ThrowsDomainException()
    {
        var campaign = Campaign.Create(
            "Test",
            999m,
            initialStock: 100,
            maxPerUser: 1,
            shardCount: 4,
            startsAt: DateTime.UtcNow.AddHours(1),
            endsAt: DateTime.UtcNow.AddHours(2));

        campaign.Activate();

        // Lambda, không phải method group: Activate() giờ trả CampaignTransition + có
        // optional param (task 11.2), nên method group không convert sang Action được nữa.
        var act = () => campaign.Activate();
        act.Should().Throw<DomainException>();
    }

    [Fact]
    public void MarkSoldOut_WhenActive_ChangesStatusToSoldOut()
    {
        var campaign = Campaign.Create(
            "Test",
            999m,
            initialStock: 100,
            maxPerUser: 1,
            shardCount: 4,
            startsAt: DateTime.UtcNow.AddHours(1),
            endsAt: DateTime.UtcNow.AddHours(2));

        campaign.Activate();
        campaign.MarkSoldOut();

        campaign.Status.Should().Be(CampaignStatus.SoldOut);
    }
}
