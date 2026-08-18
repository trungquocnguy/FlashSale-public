using System.Collections.Concurrent;

namespace FlashSale.SseService.Services;

/// <summary>
/// In-memory registry mapping userId → open SSE connections.
/// 1 user có thể có nhiều connections (multi-device). Broadcast tới tất cả.
///
/// Thread-safe: ConcurrentDictionary + SemaphoreSlim bảo vệ list writes.
/// </summary>
public sealed class ConnectionRegistry
{
    private readonly ConcurrentDictionary<Guid, List<SseConnection>> _connections = new();

    public void Register(Guid userId, SseConnection connection)
    {
        var list = _connections.GetOrAdd(userId, _ => []);
        lock (list) { list.Add(connection); }
    }

    public void Unregister(Guid userId, SseConnection connection)
    {
        if (!_connections.TryGetValue(userId, out var list))
        {
            return;
        }

        lock (list)
        {
            list.Remove(connection);
            if (list.Count == 0)
            {
                _connections.TryRemove(userId, out _);
            }
        }
    }

    public async Task BroadcastAsync(Guid userId, string rawJson, CancellationToken cancellationToken = default)
    {
        if (!_connections.TryGetValue(userId, out var list))
        {
            return;
        }

        SseConnection[] snapshot;
        lock (list) { snapshot = [.. list]; }

        foreach (var conn in snapshot)
        {
            try
            {
                await conn.WriteAsync(rawJson, cancellationToken);
            }
            catch
            {
                // Connection dead — cleanup
                Unregister(userId, conn);
            }
        }
    }

    public int GetUserConnectionCount(Guid userId)
    => _connections.TryGetValue(userId, out var list) ? list.Count : 0;

    public int GetTotalConnections()
        => _connections.Values.Sum(l => { lock (l) { return l.Count; } });
}

public sealed class SseConnection(Stream responseBody)
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public async Task WriteAsync(string payload, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            // SSE format: "data: {json}\n\n"
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes($"data: {payload}\n\n");
            await responseBody.WriteAsync(bytes, cancellationToken);
            await responseBody.FlushAsync(cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task WriteCommentAsync(string comment, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes($": {comment}\n\n");
            await responseBody.WriteAsync(bytes, cancellationToken);
            await responseBody.FlushAsync(cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }
}