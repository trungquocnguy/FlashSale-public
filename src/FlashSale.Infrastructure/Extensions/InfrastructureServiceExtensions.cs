using FlashSale.Application.Interfaces;
using FlashSale.Application.Services;
using FlashSale.Infrastructure.Messaging;
using FlashSale.Infrastructure.Persistence;
using FlashSale.Infrastructure.Persistence.Repositories;
using FlashSale.Infrastructure.Redis;
using FlashSale.Infrastructure.Services;
using FlashSale.Infrastructure.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace FlashSale.Infrastructure.Extensions;

public static class InfrastructureServiceExtensions
{
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        // ─── Database ─────────────────────────────────────────────────────
        services.AddDbContext<FlashSaleDbContext>(options =>
            options.UseNpgsql(configuration.GetConnectionString("Postgres")));

        // ─── Redis ────────────────────────────────────────────────────────
        // Lazy factory: connection resolved at first use, not at registration time.
        // This allows WebApplicationFactory tests to replace the registration before it connects.
        // Note: Cold-connect / first-use initialization issue
        services.AddSingleton<IConnectionMultiplexer>(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            string connectionString = config["Redis:ConnectionString"]
                ?? throw new InvalidOperationException("Redis:ConnectionString is not configured");
            return ConnectionMultiplexer.Connect(connectionString);
        });

        // ─── Repositories ─────────────────────────────────────────────────
        services.AddScoped<IOrderRepository, OrderRepository>();
        services.AddScoped<ICampaignRepository, CampaignRepository>();
        services.AddScoped<IPaymentLogRepository, PaymentLogRepository>();
        services.AddScoped<IRegistrationRepository, RegistrationRepository>();
        services.AddScoped<IWaitlistRepository, WaitlistRepository>();

        // ─── Redis Services ───────────────────────────────────────────────
        // Singleton: IConnectionMultiplexer is thread-safe, Lua script loaded once in constructor
        services.AddSingleton<IStockService, RedisStockService>();
        services.AddSingleton<IIdempotencyService, RedisIdempotencyService>();
        services.AddSingleton<ISsePublisher, RedisSsePublisher>();
        services.AddSingleton<IQueuePositionService, RedisQueuePositionService>();
        services.AddSingleton<IWhitelistService, RedisWhitelistService>();

        // ─── Rate limiting (task 5.2 / 5.3) ───────────────────────────────
        // InMemoryRateLimiter register bằng CHÍNH kiểu cụ thể, không phải IRateLimiter:
        // nó là fallback mà RedisRateLimitService inject vào, không phải một lựa chọn
        // song song cho request path. Register nó là IRateLimiter sẽ tạo hai registration
        // cho cùng service type và DI trả về cái cuối — im lặng vô hiệu hoá sliding window.
        // Singleton vì state (_lastSeen) phải sống xuyên request; scoped/transient sẽ reset
        // counter mỗi request và fallback thành no-op — đúng kiểu fail open mà DD-6 cấm.
        services.AddSingleton<InMemoryRateLimiter>();
        services.AddSingleton<IRateLimiter, RedisRateLimitService>();

        // ─── Queue token (task 7.1 / 7.2) ─────────────────────────────────
        // Singleton: stateless, chỉ giữ signing key + issuer/audience đọc một lần từ config.
        // Register ở đây nên Api có ngay qua AddInfrastructure; SseService KHÔNG gọi
        // AddInfrastructure nên tự register riêng trong Program.cs của nó — hai host phải
        // dùng cùng Jwt:Secret/Issuer/Audience, nếu lệch thì token Api phát ra sẽ bị
        // SseService coi là invalid và mọi reconnect thành 401.
        services.AddSingleton<IQueueTokenService, JwtQueueTokenService>();

        // ─── Application Services ──────────────────────────────────────────
        services.AddScoped<OrderProcessingService>();
        services.AddScoped<IMessagePublisher, MassTransitMessagePublisher>();
        services.AddScoped<IExpirySchedulerService, RabbitMqExpirySchedulerService>();

        // ─── Expiry delay topology (task 8.3) ─────────────────────────────
        // Register CÙNG CHỖ với IExpirySchedulerService, có chủ đích: spec
        // delivery-resilience § "Topology is present before any scheduling call" yêu cầu
        // topology tồn tại ở mọi host schedule được expiry. Scheduler register ở đây, nên
        // declarer cũng ở đây — không host nào resolve được scheduler mà thiếu topology.
        //
        // Raw AMQP, KHÔNG qua MassTransit ReceiveEndpoint: một ReceiveEndpoint trên delay queue
        // sẽ attach receiver, hút message ra ngay và đẩy vào {queue}_skipped, bóp TTL về 0.
        // Chi tiết + số đo trong doc-comment của ExpiryTopologyDeclarer.
        services.AddSingleton<ExpiryTopologyDeclarer>();
        services.AddHostedService<ExpiryTopologyHostedService>();

        // Phase 2 — đăng ký sau khi implement WaitlistService + PaymentProcessingService
        services.AddScoped<WaitlistService>();
        services.AddScoped<PaymentProcessingService>();

        // ─── Metrics (task 12.4) ──────────────────────────────────────────
        // KHÔNG đăng ký MetricsCollectorService ở đây. AddInfrastructure được gọi bởi Api,
        // Worker VÀ PaymentService, nên đăng ký tại đây nghĩa là mọi host đều chạy collector.
        //
        // Hai vấn đề, cả hai đã đo trên stack 3 Api + 2 Worker:
        //
        //  1. Cả 3 Api cùng emit flashsale_queue_depth cho cùng một campaign → 6 series cho
        //     2 campaign, và sum() trong Prometheus trả về gấp 3 giá trị thật. Gauge này mô
        //     tả trạng thái TOÀN hệ thống, không phải phần việc của từng instance như
        //     counter/histogram.
        //
        //  2. Gauge được đăng ký trên FlashSaleMetrics.ApiMeterName, nhưng Worker gọi
        //     AddFlashSaleTelemetry với WorkerMeterName. Khi Worker thắng lease, nó thu dữ
        //     liệu đúng nhưng KHÔNG endpoint nào expose được — gauge biến mất hoàn toàn.
        //     Quan sát thật: sau khi kill Api leader, worker-2 giành lease và cả hai Api còn
        //     lại đều báo 0 series.
        //
        // Nên collector phải được đăng ký ở host sở hữu ApiMeterName —
        // AddFlashSaleMetricsCollector() gọi từ Api/Program.cs. Lease Redis bên trong nó vẫn
        // cần thiết để 3 Api không cùng thu.

        return services;
    }

    /// <summary>
    /// Đăng ký background service thu <c>flashsale_queue_depth</c> và
    /// <c>flashsale_stock_remaining</c> (task 12.4).
    ///
    /// <para>
    /// Tách khỏi <see cref="AddInfrastructure"/> và gọi RIÊNG từ host nào sở hữu
    /// <c>FlashSaleMetrics.ApiMeterName</c> — hiện tại là Api. Hai gauge này đăng ký trên
    /// meter đó, nên chạy collector ở một host dùng meter khác (Worker dùng
    /// <c>WorkerMeterName</c>) sẽ thu dữ liệu mà không có endpoint nào expose được.
    /// </para>
    ///
    /// <para>
    /// Bên trong vẫn có lease Redis để đúng một instance thu, vì Api chạy nhiều bản.
    /// Gọi hàm này ở nhiều service khác nhau là an toàn về mặt số liệu (lease chặn), nhưng
    /// vô nghĩa nếu service đó không đăng ký ApiMeterName.
    /// </para>
    /// </summary>
    public static IServiceCollection AddFlashSaleMetricsCollector(this IServiceCollection services)
    {
        services.AddHostedService<MetricsCollectorService>();
        return services;
    }
}
