using FlashSale.Application.DTOs;
using FlashSale.Application.Interfaces;
using FlashSale.Application.Services;
using FlashSale.Domain.Entities;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace FlashSale.UnitTests.Application;

/// <summary>
/// Stub cho Npgsql.PostgresException. <c>OrderProcessingService.IsDuplicateKeyException</c>
/// nhận diện theo <c>GetType().Name == "PostgresException"</c> + message chứa <c>"23505"</c>,
/// nên tên class này phải giữ đúng — nó là thứ được so sánh, không phải kiểu thật.
/// Cách này để FlashSale.UnitTests không phải reference Npgsql chỉ để dựng một exception.
/// </summary>
internal sealed class PostgresException(string message) : Exception(message);

public class OrderProcessingServiceTests
{
    private readonly ICampaignRepository _campaignRepo;
    private readonly IOrderRepository _orderRepo;
    private readonly IStockService _stockService;
    private readonly IExpirySchedulerService _expiryScheduler;
    private readonly ISsePublisher _ssePublisher;
    private readonly OrderProcessingService _sut; // System Under Test

    public OrderProcessingServiceTests()
    {
        _campaignRepo = Substitute.For<ICampaignRepository>();
        _orderRepo = Substitute.For<IOrderRepository>();
        _stockService = Substitute.For<IStockService>();
        _expiryScheduler = Substitute.For<IExpirySchedulerService>();
        _ssePublisher = Substitute.For<ISsePublisher>();

        var logger = Substitute.For<ILogger<OrderProcessingService>>();

        _sut = new OrderProcessingService(
            _campaignRepo, _orderRepo, _stockService, _expiryScheduler, _ssePublisher, logger);
    }

    private static Campaign CreateActiveCampaign()
    {
        var campaign = Campaign.Create(
            "Test Sale",
            999m,
            initialStock: 100,
            maxPerUser: 1,
            shardCount: 4,
            startsAt: DateTime.UtcNow.AddHours(-1),
            endsAt: DateTime.UtcNow.AddHours(1));
        campaign.Activate();
        return campaign;
    }

    [Fact]
    public async Task ProcessAsync_WhenCampaignNotFound_ReturnsNotFound()
    {
        _campaignRepo.GetByIdAsync(Arg.Any<Guid>())
            .Returns((Campaign?)null);

        var result = await _sut.ProcessAsync(Guid.NewGuid(), Guid.NewGuid());

        result.Status.Should().Be("not_found");
    }

    [Fact]
    public async Task ProcessAsync_WhenCampaignNotActive_ReturnsRejected()
    {
        var campaign = Campaign.Create(
            "Test", 999m, 100, 1, 4,
            DateTime.UtcNow.AddHours(1),
            DateTime.UtcNow.AddHours(2));
        // Status = Scheduled (not Active)

        _campaignRepo.GetByIdAsync(Arg.Any<Guid>())
            .Returns(campaign);

        var result = await _sut.ProcessAsync(Guid.NewGuid(), campaign.Id);

        result.Status.Should().Be("rejected");
    }

    [Fact]
    public async Task ProcessAsync_WhenDuplicateOrder_ReturnsDuplicate()
    {
        var campaign = CreateActiveCampaign();
        var userId = Guid.NewGuid();

        _campaignRepo.GetByIdAsync(campaign.Id).Returns(campaign);
        _orderRepo.ExistsAsync(userId, campaign.Id).Returns(true);

        var result = await _sut.ProcessAsync(userId, campaign.Id);

        result.Status.Should().Be("duplicate");
    }

    [Fact]
    public async Task ProcessAsync_WhenStockEmpty_ReturnsSoldOut()
    {
        var campaign = CreateActiveCampaign();
        var userId = Guid.NewGuid();

        _campaignRepo.GetByIdAsync(campaign.Id).Returns(campaign);
        _orderRepo.ExistsAsync(userId, campaign.Id).Returns(false);
        _stockService.DecrementStockAsync(campaign.Id, userId, campaign.ShardCount)
            .Returns(new StockDecrementResult(Success: false, RemainingStock: 0));

        var result = await _sut.ProcessAsync(userId, campaign.Id);

        result.Status.Should().Be("sold_out");
    }

    [Fact]
    public async Task ProcessAsync_HappyPath_ReturnsReservedWithOrderId()
    {
        var campaign = CreateActiveCampaign();
        var userId = Guid.NewGuid();

        _campaignRepo.GetByIdAsync(campaign.Id).Returns(campaign);
        _orderRepo.ExistsAsync(userId, campaign.Id).Returns(false);
        _stockService.DecrementStockAsync(campaign.Id, userId, campaign.ShardCount)
            .Returns(new StockDecrementResult(Success: true, RemainingStock: 9));
        _orderRepo.CreateAsync(Arg.Any<Order>())
            .Returns(callInfo => callInfo.Arg<Order>()); // Return input order

        var result = await _sut.ProcessAsync(userId, campaign.Id);

        result.Status.Should().Be("reserved");
        result.OrderId.Should().NotBeNull();
    }

    [Fact]
    public async Task ProcessAsync_WhenDbFailAfterStockDecr_RollsBackStock()
    {
        var campaign = CreateActiveCampaign();
        var userId = Guid.NewGuid();

        _campaignRepo.GetByIdAsync(campaign.Id).Returns(campaign);
        _orderRepo.ExistsAsync(userId, campaign.Id).Returns(false);
        _stockService.DecrementStockAsync(campaign.Id, userId, campaign.ShardCount)
            .Returns(new StockDecrementResult(Success: true, RemainingStock: 9, ShardId: 2));
        _orderRepo.CreateAsync(Arg.Any<Order>())
            .ThrowsAsync(new Exception("DB connection lost"));

        var act = () => _sut.ProcessAsync(userId, campaign.Id);

        await act.Should().ThrowAsync<Exception>();

        // Rollback phải trỏ ĐÚNG shard đã bị trừ (2), không phải shard suy từ hash(userId).
        // Cross-shard fallback (PRD DD-1) có thể trừ ở shard khác shard hash; rollback vào
        // shard hash sẽ cộng stock vào sai chỗ và tổng stock không còn khớp hàng thật.
        await _stockService.Received(1)
            .RollbackStockAsync(campaign.Id, userId, campaign.ShardCount, 2);
    }

    [Fact]
    public async Task ProcessAsync_OnDuplicateKeyRace_RollsBackToDecrementedShard()
    {
        var campaign = CreateActiveCampaign();
        var userId = Guid.NewGuid();

        _campaignRepo.GetByIdAsync(campaign.Id).Returns(campaign);
        _orderRepo.ExistsAsync(userId, campaign.Id).Returns(false);
        _stockService.DecrementStockAsync(campaign.Id, userId, campaign.ShardCount)
            .Returns(new StockDecrementResult(Success: true, RemainingStock: 4, ShardId: 3));

        // 23505 = unique_violation: hai message cùng lọt qua ExistsAsync trước khi ai kịp INSERT.
        // IsDuplicateKeyException nhận diện theo TÊN type + message chứa "23505", nên stub này
        // đủ để đi vào đúng nhánh catch mà UnitTests không phải reference Npgsql.
        _orderRepo.CreateAsync(Arg.Any<Order>())
            .ThrowsAsync(new PostgresException("duplicate key value violates unique constraint (23505)"));

        var result = await _sut.ProcessAsync(userId, campaign.Id);

        result.Status.Should().Be("duplicate", because: "23505 phải rơi vào nhánh duplicate, không re-throw");
        await _stockService.Received(1)
            .RollbackStockAsync(campaign.Id, userId, campaign.ShardCount, 3);
    }

    [Fact]
    public async Task ProcessAsync_PersistsDecrementedShardIdOnOrder()
    {
        var campaign = CreateActiveCampaign();
        var userId = Guid.NewGuid();
        Order? captured = null;

        _campaignRepo.GetByIdAsync(campaign.Id).Returns(campaign);
        _orderRepo.ExistsAsync(userId, campaign.Id).Returns(false);
        _stockService.DecrementStockAsync(campaign.Id, userId, campaign.ShardCount)
            .Returns(new StockDecrementResult(Success: true, RemainingStock: 7, ShardId: 1));
        await _orderRepo.CreateAsync(Arg.Do<Order>(o => captured = o));

        await _sut.ProcessAsync(userId, campaign.Id);

        // Order PHẢI mang shard thật: hai đường rollback (OrderExpiryConsumer,
        // PaymentProcessingService) chạy nhiều phút sau ở process khác và order là
        // nguồn duy nhất biết shard nào đã bị trừ.
        captured.Should().NotBeNull();
        captured!.StockShardId.Should().Be(1);
    }

    [Fact]
    public async Task ProcessAsync_FromWaitlist_PersistsFlagOnOrder()
    {
        var campaign = CreateActiveCampaign();
        var userId = Guid.NewGuid();
        Order? captured = null;

        _campaignRepo.GetByIdAsync(campaign.Id).Returns(campaign);
        _orderRepo.ExistsAsync(userId, campaign.Id).Returns(false);
        _stockService.DecrementStockAsync(campaign.Id, userId, campaign.ShardCount)
            .Returns(new StockDecrementResult(Success: true, RemainingStock: 7, ShardId: 0));
        await _orderRepo.CreateAsync(Arg.Do<Order>(o => captured = o));

        await _sut.ProcessAsync(userId, campaign.Id, fromWaitlist: true);

        // Bug đã ghi ở nhật ký group 6: ProcessAsync nhận fromWaitlist nhưng không truyền
        // xuống Order.Create, nên orders.from_waitlist luôn false kể cả order sinh từ
        // waitlist. Sửa cùng lúc với DD-1 vì cùng một dòng Order.Create.
        captured.Should().NotBeNull();
        captured!.FromWaitlist.Should().BeTrue();
    }
}
