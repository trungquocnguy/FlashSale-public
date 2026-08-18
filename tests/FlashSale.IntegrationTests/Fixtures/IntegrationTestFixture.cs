using FlashSale.Infrastructure.Extensions;
using FlashSale.Infrastructure.ExternalServices;
using FlashSale.Infrastructure.Messaging;
using FlashSale.Infrastructure.Messaging.Consumers;
using MassTransit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using StackExchange.Redis;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Testcontainers.Redis;

namespace FlashSale.IntegrationTests.Fixtures;

public class IntegrationTestFixture : WebApplicationFactory<Program>, IAsyncLifetime
{
    private const string _rabbitMqUsername = "test";
    private const string _rabbitMqPassword = "test";

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine")
        .WithDatabase("flashsale_test")
        .WithUsername("test")
        .WithPassword("test")
        .Build();

    private readonly RedisContainer _redis = new RedisBuilder("redis:7-alpine")
        .Build();

    private readonly RabbitMqContainer _rabbitmq = new RabbitMqBuilder("rabbitmq:3.13-management-alpine")
        .WithUsername(_rabbitMqUsername)
        .WithPassword(_rabbitMqPassword)
        .Build();

    public HttpClient TestClient { get; private set; } = null!;

    /// <summary>
    /// Connection string tới Redis container của fixture.
    ///
    /// <para>
    /// SSE test host (task 7.4) dựng <c>IConnectionMultiplexer</c> RIÊNG thay vì dùng chung
    /// instance của Api host: production là hai process (Api publish, SseService subscribe),
    /// và dùng chung một multiplexer sẽ che mất chính cái đang cần chứng minh — event đi
    /// qua Redis Pub/Sub thật, không phải qua một object in-process.
    /// </para>
    ///
    /// <para><c>allowAdmin=true</c> vì <see cref="FlushRedisAsync"/> cần FLUSHALL.</para>
    /// </summary>
    public string RedisConnectionString =>
        $"{_redis.Hostname}:{_redis.GetMappedPublicPort(6379)},abortConnect=false,allowAdmin=true";

    /// <summary>
    /// Toạ độ broker ephemeral của fixture, để một test dựng bus MassTransit RIÊNG trỏ vào
    /// cùng broker đó (task 8.5: cần một consumer luôn throw, mà không được thêm consumer rác
    /// vào bus chính của fixture — nó dùng chung cho mọi test khác).
    /// </summary>
    public (string Host, ushort Port, string Username, string Password) RabbitMqCoordinates
    {
        get
        {
            var uri = new Uri(_rabbitmq.GetConnectionString());
            return (uri.Host, (ushort)uri.Port, _rabbitMqUsername, _rabbitMqPassword);
        }
    }

    /// <summary>
    /// Raw AMQP connection tới broker ephemeral của fixture. Dùng để đọc thẳng
    /// queue arguments / message property mà MassTransit không expose ra ngoài
    /// (task 3.5: chứng minh priority thật sự đi qua fanout exchange vào queue).
    /// </summary>
    public RabbitMQ.Client.IConnection CreateRawAmqpConnection()
    {
        var uri = new Uri(_rabbitmq.GetConnectionString());
        var factory = new RabbitMQ.Client.ConnectionFactory
        {
            HostName = uri.Host,
            Port = uri.Port,
            UserName = _rabbitMqUsername,
            Password = _rabbitMqPassword
        };
        return factory.CreateConnection();
    }

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        await _redis.StartAsync();
        await _rabbitmq.StartAsync();

        // CreateClient() triggers ConfigureWebHost → builds the host
        TestClient = CreateClient();

        // Run migrations AFTER the host is built (not inside ConfigureServices)
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
        await db.Database.MigrateAsync();
    }

    public new async Task DisposeAsync()
    {
        TestClient?.Dispose();
        await Task.WhenAll(
            _postgres.DisposeAsync().AsTask(),
            _redis.DisposeAsync().AsTask(),
            _rabbitmq.DisposeAsync().AsTask());
        await base.DisposeAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        // PaymentService:BaseUrl giờ do src/FlashSale.Api/appsettings.Testing.json cung cấp
        // (group 4). Trước đó fixture phải tự set env var PaymentService__BaseUrl: environment
        // = "Testing" nên config chain load appsettings.json + appsettings.Testing.json, KHÔNG
        // load appsettings.Development.json — nơi duy nhất từng định nghĩa key này. Thiếu key
        // thì AddResilientPaymentHttpClient throw ngay lúc dựng host và toàn bộ integration
        // test chết tại CreateClient() trước khi chạm vào test nào.
        //
        // Stopgap đó đã bỏ. Nếu test chết lại với "PaymentService:BaseUrl is not configured"
        // thì nguyên nhân là appsettings.Testing.json không tới được content root của host,
        // không phải thiếu env var — đừng thêm env var lại, sửa chỗ copy file.

        builder.ConfigureAppConfiguration((ctx, config) =>
        {
            // Override RabbitMQ config từ Testcontainers URI.
            // MassTransit dùng Host/Port/Username/Password riêng biệt.
            var uri = new Uri(_rabbitmq.GetConnectionString());
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RabbitMQ:Host"] = uri.Host,
                ["RabbitMQ:Port"] = uri.Port.ToString(),
                ["RabbitMQ:Username"] = _rabbitMqUsername,
                ["RabbitMQ:Password"] = _rabbitMqPassword
            });
        });

        builder.ConfigureServices(services =>
        {
            // Remove existing DbContext registration
            var dbDescriptor = services.SingleOrDefault(
                d => d.ServiceType == typeof(DbContextOptions<FlashSaleDbContext>));
            if (dbDescriptor != null)
            {
                services.Remove(dbDescriptor);
            }

            // Remove existing Redis registration
            var redisDescriptor = services.SingleOrDefault(
                d => d.ServiceType == typeof(IConnectionMultiplexer));
            if (redisDescriptor != null)
            {
                services.Remove(redisDescriptor);
            }

            // Remove Singleton Redis services so they get recreated with the test IConnectionMultiplexer
            RemoveService<Application.Interfaces.IStockService>(services);
            RemoveService<Application.Interfaces.IIdempotencyService>(services);

            // Add test DbContext
            services.AddDbContext<FlashSaleDbContext>(options =>
                options.UseNpgsql(_postgres.GetConnectionString()));

            // Add test Redis (allowAdmin needed for FLUSHALL in test cleanup)
            services.AddSingleton<IConnectionMultiplexer>(_ =>
                ConnectionMultiplexer.Connect(RedisConnectionString));

            // Re-register Redis services with test IConnectionMultiplexer
            services.AddSingleton<Application.Interfaces.IStockService, Infrastructure.Redis.RedisStockService>();
            services.AddSingleton<Application.Interfaces.IIdempotencyService, Infrastructure.Redis.RedisIdempotencyService>();

            // ─── Register MassTransit — producer + consumer trong cùng process ──
            // Trong production: API chỉ producer, Worker chỉ consumer (2 process riêng).
            // Trong test: collapse về 1 process để test E2E dễ hơn — vẫn qua RabbitMQ thật.
            //
            // Program.cs skip AddMessagingProducer khi Environment = "Testing"
            // (xem guard: if (!builder.Environment.IsEnvironment("Testing")))
            // nên ở đây chỉ cần AddMassTransit trực tiếp, không cần RemoveMassTransit hack.
            services.AddMassTransit(x =>
            {
                x.SetKebabCaseEndpointNameFormatter();
                x.AddConsumer<OrderProcessingConsumer>();
                x.AddConsumer<OrderExpiryConsumer>();

                // Dùng lại đúng hook production dùng (task 3.5) — nếu test tự khai báo
                // EnablePriority riêng thì test có thể pass trong khi production topology
                // (MassTransitExtensions.AddMessagingConsumer) đã trôi khỏi nhau.
                x.EnableOrderProcessingPriority();

                x.UsingRabbitMq((context, cfg) =>
                {
                    var uri = new Uri(_rabbitmq.GetConnectionString());
                    cfg.Host(uri.Host, (ushort)uri.Port, "/", h =>
                    {
                        h.Username(_rabbitMqUsername);
                        h.Password(_rabbitMqPassword);
                    });

                    // ─── Topology expiry TTL+DLX (task 8.3) ──────────────────────
                    // KHÔNG khai báo delay queue ở đây. Chúng do ExpiryTopologyDeclarer
                    // (raw AMQP) tạo, chạy qua ExpiryTopologyHostedService mà
                    // AddInfrastructure register — tức fixture thừa hưởng đúng topology
                    // production, không cần copy gì. Khai báo bằng ReceiveEndpoint sẽ attach
                    // receiver và bóp TTL về 0 (xem doc-comment của declarer).

                    // ─── Retry + jitter (task 8.2 / 8.2b) ────────────────────────
                    // Cùng một hàm production dùng: retry áp cho MỌI consumer endpoint,
                    // kể cả của fixture này. Copy lại r.Exponential(...) ở đây sẽ cho một
                    // test xanh trên policy mà production không chạy.
                    cfg.UseFlashSaleMessageRetry();

                    // ─── Dead-letter logging (task 8.2c) ─────────────────────────
                    // Cũng đi qua helper của production: DeadLetterLoggingTests bắt log
                    // của observer NÀY, nên nếu production quên gắn observer thì test đỏ.
                    cfg.UseFlashSaleDeadLetterLogging(context);

                    cfg.ConfigureEndpoints(context);
                });
            });

            // ─── Mock payment gateway, in-process ────────────────────────────
            // Api không register IPaymentGateway (đó là việc của PaymentService),
            // nhưng ConfigureMockGateway/InProcessPaymentGatewayHandler cần resolve
            // được nó ngay trong host của test. Singleton để cache idempotency của
            // MockPaymentGateway sống suốt đời container, giống PaymentService thật.
            services.AddSingleton<IPaymentGateway, MockPaymentGateway>();

            // Thay primary handler của named client "PaymentService": Polly pipeline
            // (retry → circuit breaker → timeout) của AddResilientPaymentHttpClient vẫn
            // chạy nguyên vẹn phía trước; chỉ có cú gọi HTTP thật ra ngoài tiến trình
            // (không có PaymentService nào lắng nghe localhost:5010 trong test) được
            // thay bằng gọi gateway trực tiếp trong process. Xem InProcessPaymentGatewayHandler
            // để biết vì sao nó phải map status code y hệt PaymentService thật.
            services.AddHttpClient(PaymentClientExtensions.ClientName)
                .ConfigurePrimaryHttpMessageHandler(sp =>
                    new InProcessPaymentGatewayHandler(sp.GetRequiredService<IPaymentGateway>()));
        });
    }

    private static void RemoveService<T>(IServiceCollection services)
    {
        var descriptor = services.SingleOrDefault(d => d.ServiceType == typeof(T));
        if (descriptor != null)
        {
            services.Remove(descriptor);
        }
    }

    public IDatabase GetRedisDatabase()
    {
        var redis = Services.GetRequiredService<IConnectionMultiplexer>();
        return redis.GetDatabase();
    }

    public IServiceScope CreateTestScope() => Services.CreateScope();

    public async Task FlushRedisAsync()
    {
        var redis = Services.GetRequiredService<IConnectionMultiplexer>();
        var server = redis.GetServer(redis.GetEndPoints()[0]);
        await server.FlushAllDatabasesAsync();
    }

    public async Task CleanDatabaseAsync()
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
        await db.Database.ExecuteSqlRawAsync("""
            TRUNCATE TABLE payment_logs CASCADE;
            TRUNCATE TABLE order_transitions CASCADE;
            TRUNCATE TABLE orders CASCADE;
            TRUNCATE TABLE campaigns CASCADE;
        """);
    }

    /// <summary>
    /// Poll DB cho đến khi có order được tạo, hoặc timeout.
    /// Dùng trong tests để chờ Worker consume xong message.
    /// </summary>
    public async Task<bool> WaitForOrderAsync(
        Guid campaignId,
        Guid userId,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var scope = CreateTestScope();
            var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
            bool exists = await db.Orders
                .AnyAsync(o => o.UserId == userId && o.CampaignId == campaignId);
            if (exists)
            {
                return true;
            }

            await Task.Delay(100);
        }
        return false;
    }

    private readonly Dictionary<string, string?> _dynamicConfig = new()
    {
        ["PaymentGateway:SuccessRate"] = "0.75",
        ["PaymentGateway:TimeoutRate"] = "0.05",
        ["PaymentGateway:MinDelayMs"] = "10",
        ["PaymentGateway:MaxDelayMs"] = "30"
    };

    public void ConfigureMockGateway(
    double? successRate = null,
    double? timeoutRate = null,
    int? minDelayMs = null,
    int? maxDelayMs = null)
    {
        if (successRate.HasValue) { _dynamicConfig["PaymentGateway:SuccessRate"] = successRate.Value.ToString("F2"); }
        if (timeoutRate.HasValue) { _dynamicConfig["PaymentGateway:TimeoutRate"] = timeoutRate.Value.ToString("F2"); }
        if (minDelayMs.HasValue) { _dynamicConfig["PaymentGateway:MinDelayMs"] = minDelayMs.Value.ToString(); }
        if (maxDelayMs.HasValue) { _dynamicConfig["PaymentGateway:MaxDelayMs"] = maxDelayMs.Value.ToString(); }

        // Recreate MockPaymentGateway singleton bằng cách lấy lại từ scope
        // (Trong test, PaymentService + API chạy chung một process qua WebApplicationFactory)
        var gateway = Services.GetService<IPaymentGateway>();
        (gateway as MockPaymentGateway)?.Reload(_dynamicConfig);
    }

    public async Task<bool> WaitForOrderStatusAsync(
        Guid orderId,
        OrderStatus expectedStatus,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var scope = CreateTestScope();
            var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
            bool matches = await db.Orders
                .AnyAsync(o => o.Id == orderId && o.Status == expectedStatus);
            if (matches)
            {
                return true;
            }

            await Task.Delay(100);
        }
        return false;
    }

    public async Task<int> WaitForOrderCountAsync(
        Guid campaignId,
        int expectedCount,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        int lastCount = 0;
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var scope = CreateTestScope();
            var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
            lastCount = await db.Orders.CountAsync(o => o.CampaignId == campaignId);
            if (lastCount >= expectedCount)
            {
                return lastCount;
            }

            await Task.Delay(200);
        }
        return lastCount;
    }
}
