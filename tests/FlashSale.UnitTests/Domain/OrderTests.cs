using FlashSale.Domain.Entities;
using FlashSale.Domain.Enums;
using FlashSale.Domain.Exceptions;
using FluentAssertions;

namespace FlashSale.UnitTests.Domain;

public class OrderTests
{
    [Fact]
    public void Create_WithValidInput_ReturnsReservedOrder()
    {
        var userId = Guid.NewGuid();
        var campaignId = Guid.NewGuid();

        var order = Order.Create(userId, campaignId, 999.00m);

        order.Id.Should().NotBeEmpty();
        order.UserId.Should().Be(userId);
        order.CampaignId.Should().Be(campaignId);
        order.Status.Should().Be(OrderStatus.Reserved);
        order.LockedPrice.Should().Be(999.00m);
        order.ExpiresAt.Should().BeAfter(DateTimeOffset.UtcNow);
    }

    [Fact]
    public void Create_WithEmptyUserId_ThrowsDomainException()
    {
        var act = () => Order.Create(Guid.Empty, Guid.NewGuid(), 999.00m);

        act.Should().Throw<DomainException>()
            .WithMessage("*UserId*");
    }

    [Fact]
    public void Create_WithZeroPrice_ThrowsDomainException()
    {
        var act = () => Order.Create(Guid.NewGuid(), Guid.NewGuid(), 0m);

        act.Should().Throw<DomainException>()
            .WithMessage("*LockedPrice*");
    }

    [Fact]
    public void IsExpired_WhenExpiresAtInFuture_ReturnsFalse()
    {
        var order = Order.Create(Guid.NewGuid(), Guid.NewGuid(), 999.00m);

        order.IsExpired().Should().BeFalse();
    }

    [Fact]
    public void IsExpired_WhenExpiresAtInPast_ReturnsTrue()
    {
        var order = Order.Create(Guid.NewGuid(), Guid.NewGuid(), 999.00m);

        // Dùng overload với explicit time
        order.IsExpired(DateTimeOffset.UtcNow.AddMinutes(10)).Should().BeTrue();
    }
}
