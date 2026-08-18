using FlashSale.Domain.Entities;
using FlashSale.Domain.Enums;
using FlashSale.Domain.Exceptions;
using FluentAssertions;

namespace FlashSale.UnitTests.Domain;

public class OrderStateMachineTests
{
    private static Order CreateReservedOrder()
        => Order.Create(Guid.NewGuid(), Guid.NewGuid(), 999m);

    [Fact]
    public void Reserved_To_Paying_Is_Valid()
    {
        var order = CreateReservedOrder();

        var transition = order.TransitionTo(OrderStatus.Paying, "user");

        order.Status.Should().Be(OrderStatus.Paying);
        transition.FromStatus.Should().Be(OrderStatus.Reserved);
        transition.ToStatus.Should().Be(OrderStatus.Paying);
    }

    [Fact]
    public void Reserved_To_Cancelled_Is_Valid()
    {
        var order = CreateReservedOrder();

        var transition = order.TransitionTo(OrderStatus.Cancelled, "expiry", "5min expired");

        order.Status.Should().Be(OrderStatus.Cancelled);
        order.CancelReason.Should().Be("5min expired");
        order.CancelledAt.Should().NotBeNull();
    }

    [Fact]
    public void Paying_To_Confirmed_Is_Valid()
    {
        var order = CreateReservedOrder();
        order.TransitionTo(OrderStatus.Paying, "user");

        order.TransitionTo(OrderStatus.Confirmed, "payment", "Gateway success");

        order.Status.Should().Be(OrderStatus.Confirmed);
        order.ConfirmedAt.Should().NotBeNull();
    }

    [Fact]
    public void Paying_To_Cancelled_Is_Valid()
    {
        var order = CreateReservedOrder();
        order.TransitionTo(OrderStatus.Paying, "user");

        order.TransitionTo(OrderStatus.Cancelled, "payment", "Card declined");

        order.Status.Should().Be(OrderStatus.Cancelled);
    }

    [Fact]
    public void Reserved_To_Confirmed_Is_Invalid()
    {
        var order = CreateReservedOrder();

        Action act = () => order.TransitionTo(OrderStatus.Confirmed, "test");

        act.Should().Throw<DomainException>().WithMessage("*Invalid transition*");
    }

    [Fact]
    public void Confirmed_Is_Final_State()
    {
        var order = CreateReservedOrder();
        order.TransitionTo(OrderStatus.Paying, "user");
        order.TransitionTo(OrderStatus.Confirmed, "payment");

        Action act = () => order.TransitionTo(OrderStatus.Cancelled, "admin");

        act.Should().Throw<DomainException>();
    }

    [Fact]
    public void Cancelled_Is_Final_State()
    {
        var order = CreateReservedOrder();
        order.TransitionTo(OrderStatus.Cancelled, "expiry");

        Action act = () => order.TransitionTo(OrderStatus.Paying, "user");

        act.Should().Throw<DomainException>();
    }

    [Fact]
    public void TryExtend_First_Time_Succeeds_And_Adds_Two_Minutes()
    {
        var order = CreateReservedOrder();
        var originalExpiry = order.ExpiresAt;

        var extended = order.TryExtend();

        extended.Should().BeTrue();
        order.Extended.Should().BeTrue();
        order.ExpiresAt.Should().BeCloseTo(originalExpiry.AddMinutes(2), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void TryExtend_Second_Time_Returns_False()
    {
        var order = CreateReservedOrder();
        order.TryExtend();
        var expiryAfterFirstExtend = order.ExpiresAt;

        var extendedAgain = order.TryExtend();

        extendedAgain.Should().BeFalse();
        order.ExpiresAt.Should().Be(expiryAfterFirstExtend); // không thay đổi
    }

    [Fact]
    public void IncrementPaymentAttempt_Returns_Sequence()
    {
        var order = CreateReservedOrder();

        order.IncrementPaymentAttempt().Should().Be(1);
        order.IncrementPaymentAttempt().Should().Be(2);
        order.PaymentAttemptCount.Should().Be(2);
    }
}