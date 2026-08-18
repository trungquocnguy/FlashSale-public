namespace FlashSale.Application.Messages;

/// <summary>
/// Delayed message. Worker enqueue sau khi tạo order RESERVED, delay = payment window.
/// OrderExpiryConsumer nhận → check status → cancel nếu expired / extend nếu PAYING.
///
/// ReEnqueueCount = 0: initial 5min delay
/// ReEnqueueCount = 1: +2min delay (đã extend 1 lần, đang trong grace period)
/// </summary>
public sealed record OrderExpiryMessage(
    Guid OrderId,
    Guid CampaignId,
    Guid UserId,
    int ReEnqueueCount,
    DateTimeOffset ScheduledFor);