using FlashSale.Application.DTOs;
using FlashSale.Application.Interfaces;
using FlashSale.Application.Services;
using FlashSale.Domain.Entities;
using FlashSale.Domain.Enums;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace FlashSale.UnitTests.Application;

/// <summary>
/// Task 10.1 — <see cref="PaymentProcessingService"/>: SAGA compensation và các
/// precondition của nó.
///
/// <para>
/// <b>Vì sao dựng <see cref="WaitlistService"/> THẬT thay vì mock:</b> nó là class cụ thể,
/// không có interface, và method không virtual — NSubstitute không thể chặn được. Mock nó
/// bằng cách thêm interface chỉ để test sẽ là thay đổi thiết kế production vì lý do test.
/// Dựng thật với 5 interface đã mock thì rẻ, và có lợi thêm: nếu SAGA gọi waitlist sai cách
/// thì test này thấy, còn mock thì không.
/// </para>
/// </summary>
public class PaymentProcessingServiceTests
{
    private readonly IOrderRepository _orderRepo = Substitute.For<IOrderRepository>();
    private readonly ICampaignRepository _campaignRepo = Substitute.For<ICampaignRepository>();
    private readonly IStockService _stockService = Substitute.For<IStockService>();
    private readonly IPaymentLogRepository _paymentLogRepo = Substitute.For<IPaymentLogRepository>();
    private readonly ISsePublisher _ssePublisher = Substitute.For<ISsePublisher>();
    private readonly IWaitlistRepository _waitlistRepo = Substitute.For<IWaitlistRepository>();
    private readonly IMessagePublisher _publisher = Substitute.For<IMessagePublisher>();
    private readonly PaymentProcessingService _sut;

    public PaymentProcessingServiceTests()
    {
        var waitlistService = new WaitlistService(
            _waitlistRepo, _campaignRepo, _publisher, _ssePublisher, _stockService,
            Substitute.For<ILogger<WaitlistService>>());

        _sut = new PaymentProcessingService(
            _orderRepo, _campaignRepo, _stockService, _paymentLogRepo, _ssePublisher,
            waitlistService, Substitute.For<ILogger<PaymentProcessingService>>());
    }

    private static Campaign CreateCampaign() => Campaign.Create(
        name: "Test", price: 100m, initialStock: 10, maxPerUser: 1, shardCount: 4,
        startsAt: DateTimeOffset.UtcNow.AddMinutes(-1),
        endsAt: DateTimeOffset.UtcNow.AddHours(1));

    /// <summary>Order ở đúng trạng thái PAYING — điều kiện tiên quyết của HandleResultAsync.</summary>
    private static Order CreatePayingOrder(Guid campaignId, int? shardId = 2)
    {
        var order = Order.Create(Guid.NewGuid(), campaignId, 100m, stockShardId: shardId);
        order.IncrementPaymentAttempt();
        order.TransitionTo(OrderStatus.Paying, "test", "setup");
        return order;
    }

    [Fact]
    public async Task HandleResultAsync_WhenNotPaying_RejectsWithoutTouchingStock()
    {
        var campaign = CreateCampaign();
        // RESERVED, chưa chuyển sang PAYING.
        var order = Order.Create(Guid.NewGuid(), campaign.Id, 100m, stockShardId: 1);
        _campaignRepo.GetByIdAsync(campaign.Id).Returns(campaign);

        var result = await _sut.HandleResultAsync(
            order,
            new PaymentRequest(order.Id, 100m, $"{order.Id}:1", 1),
            PaymentResult.Failed("card declined"));

        result.Success.Should().BeFalse();
        result.IsCompensated.Should().BeFalse(
            "reject KHÁC compensate: chưa có gì để bù vì SAGA chưa từng chạy");

        // Quan trọng nhất: KHÔNG hoàn stock. Một order chưa PAYING nghĩa là luồng thanh toán
        // chưa bắt đầu; hoàn stock ở đây sẽ cộng thêm hàng không ai trừ → oversell.
        await _stockService.DidNotReceive().RollbackStockAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<int?>());
    }

    [Fact]
    public async Task HandleResultAsync_OnSuccess_ConfirmsAndWritesPaymentLog()
    {
        var campaign = CreateCampaign();
        var order = CreatePayingOrder(campaign.Id);
        _campaignRepo.GetByIdAsync(campaign.Id).Returns(campaign);

        var result = await _sut.HandleResultAsync(
            order,
            new PaymentRequest(order.Id, 100m, $"{order.Id}:1", 1),
            PaymentResult.Successful("GW-123", "{\"approved\":true}"));

        result.Success.Should().BeTrue();
        order.Status.Should().Be(OrderStatus.Confirmed);

        // HLD:773-785 — mỗi attempt phải có một row payment_logs.
        await _paymentLogRepo.Received(1).AddAsync(
            Arg.Is<PaymentLog>(l => l.Status == PaymentAttemptStatus.Success));

        // Confirm KHÔNG hoàn stock: hàng đã bán thật.
        await _stockService.DidNotReceive().RollbackStockAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<int?>());
    }

    [Fact]
    public async Task HandleResultAsync_OnFailure_CompensatesToOrderShardId()
    {
        var campaign = CreateCampaign();
        var order = CreatePayingOrder(campaign.Id, shardId: 3);
        _campaignRepo.GetByIdAsync(campaign.Id).Returns(campaign);

        var result = await _sut.HandleResultAsync(
            order,
            new PaymentRequest(order.Id, 100m, $"{order.Id}:1", 1),
            PaymentResult.Failed("insufficient funds"));

        result.IsCompensated.Should().BeTrue();
        order.Status.Should().Be(OrderStatus.Cancelled);

        // Shard 3 — giá trị order MANG, không phải shard suy từ hash(userId). Cross-shard
        // fallback (PRD DD-1) có thể đã trừ ở shard khác, và compensation chạy ở process
        // khác nên order là nguồn duy nhất biết shard nào thật sự bị trừ.
        await _stockService.Received(1).RollbackStockAsync(
            campaign.Id, order.UserId, campaign.ShardCount, 3);
    }

    [Fact]
    public async Task HandleResultAsync_OnTimeout_StillCompensatesAndLogs()
    {
        var campaign = CreateCampaign();
        var order = CreatePayingOrder(campaign.Id, shardId: 0);
        _campaignRepo.GetByIdAsync(campaign.Id).Returns(campaign);

        var result = await _sut.HandleResultAsync(
            order,
            new PaymentRequest(order.Id, 100m, $"{order.Id}:1", 1),
            PaymentResult.TimedOut("gateway timeout"));

        result.IsCompensated.Should().BeTrue(
            "timeout là infrastructure failure nhưng vẫn phải nhả stock — nếu không, hàng bị "
            + "giữ bởi một order sẽ không bao giờ confirm");
        await _stockService.Received(1).RollbackStockAsync(
            campaign.Id, order.UserId, campaign.ShardCount, 0);
        await _paymentLogRepo.Received(1).AddAsync(
            Arg.Is<PaymentLog>(l => l.Status == PaymentAttemptStatus.Timeout));
    }

    [Fact]
    public async Task HandleResultAsync_WhenStockRollbackFails_StillCancelsOrder()
    {
        var campaign = CreateCampaign();
        var order = CreatePayingOrder(campaign.Id);
        _campaignRepo.GetByIdAsync(campaign.Id).Returns(campaign);
        _stockService
            .RollbackStockAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<int?>())
            .ThrowsAsync(new Exception("Redis down"));

        var result = await _sut.HandleResultAsync(
            order,
            new PaymentRequest(order.Id, 100m, $"{order.Id}:1", 1),
            PaymentResult.Failed("declined"));

        // Redis chết KHÔNG được làm order treo ở PAYING mãi. Order đã cancel trong DB là
        // nguồn sự thật; stock lệch được reconciliation chữa sau (PRD DD-6 fail-open cho
        // đường bù trừ). Nuốt exception ở đây là có chủ đích, không phải bỏ sót.
        result.IsCompensated.Should().BeTrue();
        order.Status.Should().Be(OrderStatus.Cancelled);
    }

    [Fact]
    public async Task HandleResultAsync_WhenCampaignMissing_RejectsWithoutCompensating()
    {
        var order = CreatePayingOrder(Guid.NewGuid());
        _campaignRepo.GetByIdAsync(Arg.Any<Guid>()).Returns((Campaign?)null);

        var result = await _sut.HandleResultAsync(
            order,
            new PaymentRequest(order.Id, 100m, $"{order.Id}:1", 1),
            PaymentResult.Failed("declined"));

        result.Success.Should().BeFalse();
        // Không biết ShardCount thì không thể hoàn stock đúng chỗ. Thà để lệch cho
        // reconciliation hơn là đoán một shardCount rồi cộng vào shard không tồn tại.
        await _stockService.DidNotReceive().RollbackStockAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<int?>());
    }
}
