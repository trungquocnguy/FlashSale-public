using MassTransit;
using Microsoft.Extensions.Logging;

namespace FlashSale.Infrastructure.Messaging;

/// <summary>
/// Log ở mức <c>Error</c> khi một message đã cạn retry và bị dead-letter sang <c>_error</c>
/// (task 8.2c) — để PRD P0-8 "DLQ + alert" có một signal thật để bắn alert lên.
///
/// <para>
/// <b>Vì sao là <c>ConsumeFault</c> chứ không phải <c>catch</c> trong consumer.</b> Đã đo trên
/// bus thật: một consumer fail 2 lần rồi thành công cho 3 attempt/message và đóng góp
/// <b>0</b> <c>ConsumeFault</c>; một consumer fail mọi lần cho 4 attempt/message và đúng
/// <b>1</b> <c>ConsumeFault</c> mỗi message. Nghĩa là hook này chỉ bắn MỘT lần cho mỗi message
/// và chỉ sau khi retry đã cạn — đúng định nghĩa "terminal". Log trong <c>catch</c> của consumer
/// thì ngược lại: nó bắn ở mọi attempt, kể cả các lần fail tạm thời rồi tự khỏi, nên alert sẽ
/// nhiễu và cái đáng báo động bị chôn giữa các lần fail vô hại.
/// </para>
///
/// <para>
/// Chỉ ghi log, không nuốt exception: <c>ConsumeFault</c> chạy sau khi pipeline đã quyết định
/// dead-letter, và observer không có đường nào thay đổi quyết định đó. Nếu bản thân việc log
/// throw thì MassTransit sẽ coi đó là lỗi của observer — nên mọi thứ ở đây phải không-throw.
/// </para>
///
/// <para>
/// <b>Ngoài scope (Phase 3a):</b> route alert này tới pager/Alertmanager — xem
/// <c>design.md</c> § Deferred scope. Ở đây chỉ đảm bảo có một dòng log mức error, có cấu trúc,
/// đủ để một alert rule bám vào.
/// </para>
/// </summary>
public sealed class DeadLetterLoggingObserver(ILogger<DeadLetterLoggingObserver> logger) : IConsumeObserver
{
    public Task PreConsume<T>(ConsumeContext<T> context)
        where T : class
        => Task.CompletedTask;

    public Task PostConsume<T>(ConsumeContext<T> context)
        where T : class
        => Task.CompletedTask;

    public Task ConsumeFault<T>(ConsumeContext<T> context, Exception exception)
        where T : class
    {
        // MessageId là Guid? — một message gửi qua đường không set message id sẽ cho null,
        // và "(none)" đọc ra được nhiều hơn một Guid rỗng trông như id thật.
        string messageId = context.MessageId?.ToString() ?? "(none)";

        logger.LogError(
            exception,
            "Message dead-lettered after retries exhausted — Type {MessageType}, MessageId {MessageId}, "
            + "Queue {DestinationAddress}, terminal exception {ExceptionType}: {ExceptionMessage}",
            typeof(T).FullName,
            messageId,
            context.DestinationAddress?.ToString() ?? "(unknown)",
            exception.GetType().FullName,
            exception.Message);

        return Task.CompletedTask;
    }
}
