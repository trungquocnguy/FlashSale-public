using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlashSale.Infrastructure.Messaging;

/// <summary>
/// Chạy <see cref="ExpiryTopologyDeclarer.Declare"/> lúc khởi động host.
///
/// <para>
/// Spec <c>delivery-resilience</c> § "Topology is present before any scheduling call" yêu cầu:
/// "WHEN any service that schedules expiry checks starts up THEN the delay queues and the expiry
/// exchange are declared". <see cref="RabbitMqExpirySchedulerService"/> được register trong
/// <c>AddInfrastructure</c>, tức mọi host gọi <c>AddInfrastructure</c> (Api và Worker) đều
/// resolve được <c>IExpirySchedulerService</c> — nên hosted service này cũng register ở đó, thay
/// vì chỉ ở host có consumer.
/// </para>
///
/// <para>
/// <b>Không fail-fast.</b> Declare lỗi (broker chưa sẵn sàng) chỉ log error rồi cho host chạy
/// tiếp: Api phục vụ mọi endpoint không liên quan expiry, và MassTransit vốn tự retry kết nối
/// broker. Ném ở đây sẽ biến một broker khởi động chậm thành crash-loop của Api.
/// </para>
/// </summary>
public sealed class ExpiryTopologyHostedService(
    ExpiryTopologyDeclarer declarer,
    ILogger<ExpiryTopologyHostedService> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            declarer.Declare();
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to declare the expiry delay topology at startup. Expiry scheduling will not "
                + "work until the topology exists — check the RabbitMQ connection settings.");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
