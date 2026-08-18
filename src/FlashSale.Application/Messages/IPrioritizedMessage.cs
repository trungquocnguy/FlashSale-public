namespace FlashSale.Application.Messages;

/// <summary>
/// Message mang theo mức ưu tiên mà transport nên áp dụng lúc publish.
///
/// <para>
/// Tồn tại để tầng Infrastructure map <c>Priority</c> sang AMQP message property
/// (<c>RabbitMqSendContextExtensions.TrySetPriority</c>) mà không cần biết message
/// cụ thể là gì, và Application không cần biết AMQP là gì. Nếu chỉ để `Priority`
/// nằm trong payload thì broker sẽ không thấy — thứ tự delivery do property quyết định,
/// không do nội dung JSON.
/// </para>
///
/// <para>
/// Message mới cần ưu tiên (ví dụ waitlist offer ở task 6.2) chỉ cần implement
/// interface này là tự động được set priority — không phải sửa publisher.
/// </para>
/// </summary>
public interface IPrioritizedMessage
{
    /// <summary>Mức ưu tiên AMQP. Xem <see cref="MessagePriority"/>.</summary>
    byte Priority { get; }
}
