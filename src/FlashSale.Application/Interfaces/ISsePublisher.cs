namespace FlashSale.Application.Interfaces;

/// <summary>
/// Publish events to a per-user channel. Implementation wraps Redis Pub/Sub.
/// Fire-and-forget — nếu client không connected, event mất. Client reconnect
/// nên query current state qua REST endpoint.
/// </summary>
public interface ISsePublisher
{
    Task PublishAsync(Guid userId, object payload, CancellationToken cancellationToken = default);
}