using System.Text.Json;
using System.Text.Json.Serialization;

namespace FlashSale.Application.DTOs;

/// <summary>
/// Shape DUY NHẤT của một SSE frame trên dây: <c>{ "timestamp": ..., "payload": { "event": "...", ... } }</c>.
///
/// <para>
/// <b>Vì sao tồn tại (task 7.3).</b> Mọi publisher hiện tại đã dùng convention inline
/// <c>new { @event = "..." , ... }</c> bọc trong <c>{timestamp, payload}</c> do
/// <c>RedisSsePublisher</c> thêm vào — <see cref="SseEventEnvelope"/> (shape
/// <c>{event, timestamp, data}</c>) chưa hề được publisher nào dùng. Group 7 phải chốt MỘT
/// shape cho thứ client thật sự nhận, và chốt theo cái publisher đang phát: đổi sang
/// <see cref="SseEventEnvelope"/> sẽ đổi payload của <c>PaymentProcessingService</c>,
/// <c>OrderExpiryConsumer</c>, <c>OrderProcessingService</c> và <c>WaitlistService</c> cùng lúc.
/// </para>
///
/// <para>
/// Endpoint SSE cũng phải tự ghi frame (event <c>connected</c>) mà không đi qua Redis, nên
/// logic bọc envelope được đưa về đây để publisher và endpoint dùng chung một hàm thay vì
/// hai bản copy trôi khỏi nhau. Output byte-identical với bản cũ trong
/// <c>RedisSsePublisher.SerializeEnvelope</c> — đây là extract, KHÔNG phải đổi shape.
/// </para>
/// </summary>
public static class SseEnvelope
{
    /// <summary>
    /// camelCase + bỏ null: khớp đúng options mà <c>RedisSsePublisher</c> đã dùng.
    /// Lưu ý <c>@event</c> trong anonymous object chỉ là escape identifier của C#,
    /// tên property serialize ra là <c>event</c>.
    /// </summary>
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Bọc <paramref name="payload"/> vào envelope và serialize.
    /// </summary>
    /// <param name="payload">Anonymous object mang <c>@event</c> + các field của event.</param>
    /// <param name="timestamp">Thời điểm phát; null = <see cref="DateTimeOffset.UtcNow"/>.</param>
    public static string Serialize(object payload, DateTimeOffset? timestamp = null)
    {
        var envelope = new
        {
            Timestamp = timestamp ?? DateTimeOffset.UtcNow,
            Payload = payload
        };

        return JsonSerializer.Serialize(envelope, _jsonOptions);
    }
}
