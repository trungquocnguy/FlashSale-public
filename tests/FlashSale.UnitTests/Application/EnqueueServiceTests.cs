using FlashSale.Application.Interfaces;
using FlashSale.Application.Messages;
using FlashSale.Application.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace FlashSale.UnitTests.Application;

public class EnqueueServiceTests
{
    private readonly IMessagePublisher _publisher;
    private readonly IQueuePositionService _queuePositionService;
    private readonly IWhitelistService _whitelistService;
    private readonly IQueueTokenService _queueTokenService;
    private readonly IIdempotencyService _idempotencyService;
    private readonly EnqueueService _sut;

    public EnqueueServiceTests()
    {
        _publisher = Substitute.For<IMessagePublisher>();
        _queuePositionService = Substitute.For<IQueuePositionService>();
        _whitelistService = Substitute.For<IWhitelistService>();
        _queueTokenService = Substitute.For<IQueueTokenService>();
        _idempotencyService = Substitute.For<IIdempotencyService>();

        // Token thật không quan trọng với các test không assert riêng trên nó —
        // chỉ cần non-null để khớp hợp đồng "queued luôn có queueToken" (task 7.2).
        _queueTokenService.Issue(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<DateTimeOffset>())
            .Returns("stub-queue-token");

        var logger = Substitute.For<ILogger<EnqueueService>>();

        _sut = new EnqueueService(
            _publisher, _queuePositionService, _whitelistService, _queueTokenService,
            _idempotencyService, logger);
    }

    private ProcessOrderMessage CapturePublishedMessage()
    {
        var calls = _publisher.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IMessagePublisher.PublishAsync))
            .ToList();

        calls.Should().HaveCount(1);
        return calls[0].GetArguments()[0].Should().BeOfType<ProcessOrderMessage>().Subject;
    }

    [Fact]
    public async Task EnqueueAsync_ReservesTicketForCampaign_AndReturnsPosition()
    {
        var userId = Guid.NewGuid();
        var campaignId = Guid.NewGuid();

        _queuePositionService.ReserveTicketAsync(campaignId, Arg.Any<CancellationToken>())
            .Returns(new QueueTicket(Ticket: 42, Position: 7));

        var result = await _sut.EnqueueAsync(userId, campaignId);

        result.Status.Should().Be("queued");
        result.Position.Should().Be(7);
        await _queuePositionService.Received(1)
            .ReserveTicketAsync(campaignId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EnqueueAsync_WhenTicketUnavailable_StillQueuesWithoutPosition()
    {
        // Redis lỗi → ReserveTicketAsync trả null. Counter là telemetry, không phải
        // điều kiện tiên quyết: request vẫn phải được enqueue, chỉ mất field position.
        var campaignId = Guid.NewGuid();

        _queuePositionService.ReserveTicketAsync(campaignId, Arg.Any<CancellationToken>())
            .Returns((QueueTicket?)null);

        var result = await _sut.EnqueueAsync(Guid.NewGuid(), campaignId);

        result.Status.Should().Be("queued");
        result.Position.Should().BeNull();
        await _publisher.Received(1).PublishAsync(
            Arg.Any<ProcessOrderMessage>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EnqueueAsync_ReservesTicketBeforePublishing()
    {
        // Thứ tự quan trọng: mọi message trong queue phải có vé tương ứng.
        // Publish trước rồi mới cấp vé → consumer có thể INCR done trước khi seq tồn tại
        // → done vượt seq → depth kẹp 0 vĩnh viễn → load shedding chết.
        var campaignId = Guid.NewGuid();

        _queuePositionService.ReserveTicketAsync(campaignId, Arg.Any<CancellationToken>())
            .Returns(new QueueTicket(Ticket: 1, Position: 1));

        await _sut.EnqueueAsync(Guid.NewGuid(), campaignId);

        Received.InOrder(() =>
        {
            _queuePositionService.ReserveTicketAsync(campaignId, Arg.Any<CancellationToken>());
            _publisher.PublishAsync(Arg.Any<ProcessOrderMessage>(), Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task EnqueueAsync_WhenPublishFails_Rethrows()
    {
        // Publish fail là lỗi thật: middleware phải trả 500 và release idempotency lock.
        _queuePositionService.ReserveTicketAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new QueueTicket(Ticket: 1, Position: 1));
        _publisher.PublishAsync(Arg.Any<ProcessOrderMessage>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new Exception("broker unreachable"));

        var act = () => _sut.EnqueueAsync(Guid.NewGuid(), Guid.NewGuid());

        await act.Should().ThrowAsync<Exception>().WithMessage("broker unreachable");
    }

    // ─── 7.2 — queueToken trong response enqueue ──────────────────────────────

    [Fact]
    public async Task EnqueueAsync_ReturnsQueueToken_IssuedForThisUserAndCampaign()
    {
        // Spec sse-queue-notifications § "Token-based reconnect": response của một lần
        // enqueue thành công PHẢI mang queueToken non-empty, và token phải được phát cho
        // ĐÚNG (userId, campaignId) này — token của campaign khác sẽ bị SseEndpoints
        // reject ở bước so qt_campaign với route (task 7.3).
        var userId = Guid.NewGuid();
        var campaignId = Guid.NewGuid();

        _queueTokenService.Issue(userId, campaignId, Arg.Any<DateTimeOffset>())
            .Returns("token-for-this-pair");

        var result = await _sut.EnqueueAsync(userId, campaignId);

        result.Status.Should().Be("queued");
        result.QueueToken.Should().Be("token-for-this-pair");
        _queueTokenService.Received(1).Issue(userId, campaignId, Arg.Any<DateTimeOffset>());
    }

    [Fact]
    public async Task EnqueueAsync_IssuesTokenWithTheSameEnqueuedAtAsThePublishedMessage()
    {
        // qt_enq phải là cùng một mốc thời gian với ProcessOrderMessage.EnqueuedAt.
        // Gọi DateTimeOffset.UtcNow hai lần sẽ cho hai giá trị lệch nhau vài chục µs,
        // và khi đó "thời điểm vào hàng" mà client đọc từ token không còn là thời điểm
        // worker dùng để tính queue lag — hai con số cho cùng một sự kiện.
        var userId = Guid.NewGuid();
        var campaignId = Guid.NewGuid();

        await _sut.EnqueueAsync(userId, campaignId);

        var enqueuedAt = CapturePublishedMessage().EnqueuedAt;
        _queueTokenService.Received(1).Issue(userId, campaignId, enqueuedAt);
    }

    [Fact]
    public async Task EnqueueAsync_WhenTokenIssueThrows_StillQueuesWithoutToken()
    {
        // Token là tiện nghi cho reconnect, KHÔNG phải điều kiện để đơn hàng được nhận.
        // Nếu Issue throw (config Jwt:Secret lỗi chẳng hạn) thì hậu quả phải là mất khả
        // năng reconnect — không phải mất đơn. Cùng nguyên tắc degrade như whitelist lookup.
        var userId = Guid.NewGuid();
        var campaignId = Guid.NewGuid();

        _queueTokenService.Issue(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<DateTimeOffset>())
            .Throws(new InvalidOperationException("Jwt:Secret is not configured"));

        var result = await _sut.EnqueueAsync(userId, campaignId);

        result.Status.Should().Be("queued");
        result.QueueToken.Should().BeNull();
        await _publisher.Received(1).PublishAsync(
            Arg.Any<ProcessOrderMessage>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EnqueueAsync_WhenUserWhitelisted_PublishesAtHighPriority()
    {
        var userId = Guid.NewGuid();
        var campaignId = Guid.NewGuid();

        _whitelistService.IsWhitelistedAsync(campaignId, userId, Arg.Any<CancellationToken>())
            .Returns(true);

        var result = await _sut.EnqueueAsync(userId, campaignId);

        result.Status.Should().Be("queued");
        CapturePublishedMessage().Priority.Should().Be(MessagePriority.High);
    }

    [Fact]
    public async Task EnqueueAsync_WhenUserNotWhitelisted_StillQueuesAtNormalPriority()
    {
        // Whitelist chọn PRIORITY, không phải quyền vào cửa (design.md Decision 1).
        // User chưa đăng ký PHẢI vẫn được enqueue — không 403, không rejected.
        var userId = Guid.NewGuid();
        var campaignId = Guid.NewGuid();

        _whitelistService.IsWhitelistedAsync(campaignId, userId, Arg.Any<CancellationToken>())
            .Returns(false);

        var result = await _sut.EnqueueAsync(userId, campaignId);

        result.Status.Should().Be("queued");
        CapturePublishedMessage().Priority.Should().Be(MessagePriority.Normal);
    }

    [Fact]
    public async Task EnqueueAsync_WhenWhitelistLookupFails_DegradesToNormalPriorityAndProceeds()
    {
        // IWhitelistService hợp đồng là không throw, nhưng nếu implementation nào đó throw
        // thì hậu quả phải là mất priority — KHÔNG phải mất luôn đơn hàng. Test này chốt
        // rằng enqueue không phụ thuộc vào Redis whitelist.
        var userId = Guid.NewGuid();
        var campaignId = Guid.NewGuid();

        _whitelistService.IsWhitelistedAsync(campaignId, userId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new Exception("redis down"));

        var act = () => _sut.EnqueueAsync(userId, campaignId);

        // Nếu assertion này fail: EnqueueService đang để lỗi Redis rơi ra request path.
        await act.Should().NotThrowAsync();
        CapturePublishedMessage().Priority.Should().Be(MessagePriority.Normal);
    }
}
