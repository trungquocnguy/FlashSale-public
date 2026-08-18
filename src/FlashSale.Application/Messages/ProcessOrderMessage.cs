namespace FlashSale.Application.Messages;

/// <summary>
/// Mức priority AMQP dùng cho <see cref="ProcessOrderMessage"/>.
/// Đặt ở Application dưới dạng hằng <c>byte</c> để producer (set priority lúc publish) và
/// Infrastructure (khai báo <c>x-max-priority</c> cho queue) dùng chung một nguồn,
/// mà không kéo MassTransit vào Application.
///
/// Chỉ hai mức: RabbitMQ cấp phát cấu trúc nội bộ cho từng priority level nên
/// <c>x-max-priority</c> phải nhỏ; PRD P1-3 chỉ cần normal/high.
/// </summary>
public static class MessagePriority
{
    /// <summary>User thường — chưa đăng ký trước, không đến từ waitlist.</summary>
    public const byte Normal = 0;

    /// <summary>User đã <c>POST /register</c> (có trong whitelist) hoặc được offer từ waitlist.</summary>
    public const byte High = 5;

    /// <summary>
    /// Giá trị cho <c>x-max-priority</c> của queue. Phải &gt;= <see cref="High"/>,
    /// nếu nhỏ hơn thì broker clamp priority của message xuống mức tối đa của queue.
    /// </summary>
    public const byte MaxPriority = 5;
}

/// <summary>
/// Message contract: API publish, Worker consume.
///
/// KHÔNG thêm reference MassTransit vào Application layer — message phải là POCO.
/// MassTransit sẽ serialize/deserialize tự động qua JSON.
///
/// CorrelationId: dùng cho distributed tracing (Phase 2+) và debug.
/// EnqueuedAt: timestamp để tính queue lag và detect stale messages.
/// Priority: intent của producer. Thứ tự delivery thật do AMQP message property quyết định
///   (set qua <c>SetPriority</c> ở transport layer) — field này để log/test đọc được mà
///   không cần broker, và để consumer biết message thuộc luồng nào.
/// FromWaitlist: message sinh từ waitlist offer (task 6.2), không phải từ <c>POST /queue</c>.
/// </summary>
public sealed record ProcessOrderMessage(
    Guid CorrelationId,
    Guid CampaignId,
    Guid UserId,
    DateTimeOffset EnqueuedAt,
    byte Priority = MessagePriority.Normal,
    bool FromWaitlist = false) : IPrioritizedMessage;