using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace FlashSale.Infrastructure.HealthChecks;

/// <summary>
/// Liveness/readiness probe dùng chung cho cả 4 service (PRD P0-7, <c>Phase-2_Manual.md:1014-1027</c>).
///
/// <para>
/// <b>Đặt ở Infrastructure, KHÔNG ở <c>FlashSale.Api/HealthChecks/</c> như
/// <c>Implementing.md</c> §K7 vẽ.</b> Manual để extension trong project Api, nhưng spec
/// <c>service-observability</c> yêu cầu probe ở CẢ BỐN service — làm theo manual thì
/// PaymentService và SseService phải reference project Api chỉ để lấy hai method, tức là kéo
/// theo toàn bộ endpoint/JWT/Swagger của Api vào một service không liên quan. Cả bốn service
/// đã reference Infrastructure, và <see cref="Telemetry.TelemetryExtensions"/> nằm ở đây vì
/// đúng lý do đó, nên health check đi cùng chỗ.
/// </para>
///
/// <para>
/// <b>Vì sao dependency là tham số tường minh chứ không tự suy ra từ config.</b> "NpgSql/Redis/
/// RabbitMQ as applicable" khác nhau theo service: PaymentService chỉ có mock gateway
/// in-process, SseService chỉ đọc Redis Pub/Sub. Suy ra bằng "có connection string thì check"
/// sẽ biến một key config bỏ sót thành một probe âm thầm không check gì — đúng thất bại mà
/// task 9.2b đang sửa ở <c>/health</c> cũ của Api. Khai báo thẳng thì thiếu một dependency là
/// một dòng code sai nhìn thấy được, không phải một file config im lặng.
/// </para>
/// </summary>
public static class HealthCheckExtensions
{
    /// <summary>
    /// Tag phân biệt check của readiness. <c>/health/ready</c> lọc theo tag này;
    /// <c>/health/live</c> không chạy check nào.
    /// </summary>
    public const string ReadyTag = "ready";

    /// <summary>Tag phụ để lọc riêng nhóm hạ tầng khi cần (dashboard, debug).</summary>
    public const string InfraTag = "infra";

    /// <summary>
    /// Register health check cho đúng những dependency mà service đang chạy thật sự dùng.
    ///
    /// <para>
    /// <paramref name="dependencies"/> = <see cref="FlashSaleDependency.None"/> là hợp lệ và có
    /// nghĩa: PaymentService không chạm DB, Redis hay broker, nên <c>/health/ready</c> của nó
    /// chỉ nói "process nhận request được". Đó là câu trả lời ĐÚNG cho service đó — thêm một
    /// check Redis mà nó không dùng sẽ khiến Redis chết kéo PaymentService ra khỏi rotation dù
    /// nó vẫn charge được.
    /// </para>
    /// </summary>
    /// <param name="services">Service collection của host đang khởi tạo.</param>
    /// <param name="configuration">Nguồn đọc connection string.</param>
    /// <param name="dependencies">Những dependency BẮT BUỘC phải sống để service ready.</param>
    public static IServiceCollection AddFlashSaleHealthChecks(
        this IServiceCollection services,
        IConfiguration configuration,
        FlashSaleDependency dependencies)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        string[] readyTags = [ReadyTag, InfraTag];
        var builder = services.AddHealthChecks();

        if (dependencies.HasFlag(FlashSaleDependency.Postgres))
        {
            // Lấy connection string LÚC CHECK (factory), không phải lúc register: fixture của
            // integration test thay DbContext sau khi Program.cs đã chạy, nên đọc sớm sẽ pin
            // vào Postgres dev thay vì container của test.
            builder.AddNpgSql(
                connectionStringFactory: sp => sp.GetRequiredService<IConfiguration>()
                    .GetConnectionString("Postgres")
                    ?? throw new InvalidOperationException(
                        "ConnectionStrings:Postgres is not configured — readiness cannot check a "
                        + "database it has no address for"),
                name: "postgres",
                tags: readyTags);
        }

        if (dependencies.HasFlag(FlashSaleDependency.Redis))
        {
            builder.AddRedis(
                connectionStringFactory: sp => sp.GetRequiredService<IConfiguration>()["Redis:ConnectionString"]
                    ?? throw new InvalidOperationException(
                        "Redis:ConnectionString is not configured — readiness cannot check a Redis "
                        + "it has no address for"),
                name: "redis",
                tags: readyTags);
        }

        if (dependencies.HasFlag(FlashSaleDependency.RabbitMq))
        {
            // Health check mở connection RIÊNG của nó, không dùng lại connection của
            // MassTransit — cố ý: MassTransit tự retry ngầm và vẫn "đang kết nối" khi broker
            // chết, nên hỏi qua nó sẽ cho ready=true trên một broker không tới được.
            //
            // Dùng overload Action<IServiceProvider, options>, KHÔNG dùng overload nhận string:
            // overload string buộc phải dựng URI NGAY lúc register. Dưới
            // WebApplicationFactory, ConfigureAppConfiguration của fixture chỉ được áp trong
            // builder.Build() — tức SAU mọi dòng builder.Services.Add* của Program.cs — nên đọc
            // sớm sẽ không thấy override nào. Đo được: RabbitMQ:Host chỉ có trong
            // appsettings.Development.json, còn environment "Testing" load
            // appsettings.json + appsettings.Testing.json, nên BuildRabbitMqUri throw giữa lúc
            // khởi tạo host và 54/54 integration test chết tại CreateClient() với
            // "The entry point exited without ever building an IHost".
            //
            // Factory này chạy khi check được resolve (lần probe đầu), với IConfiguration đã
            // merge đủ — cùng lý do Postgres/Redis ở trên dùng connectionStringFactory.
            builder.AddRabbitMQ(
                setup: (sp, options) => options.ConnectionUri =
                    BuildRabbitMqUri(sp.GetRequiredService<IConfiguration>()),
                name: "rabbitmq",
                tags: readyTags);
        }

        return services;
    }

    /// <summary>
    /// Map <c>/health/live</c> (không check dependency) và <c>/health/ready</c> (lọc theo
    /// <see cref="ReadyTag"/>, 503 khi bất kỳ check fail).
    ///
    /// <para>
    /// Hai đường tách nhau vì orchestrator dùng chúng cho hai quyết định khác nhau: liveness
    /// fail → RESTART pod, readiness fail → rút khỏi load balancer nhưng để pod sống. Cho
    /// liveness check DB nghĩa là Postgres nấc một nhịp sẽ restart cả đàn pod đang chạy tốt.
    /// </para>
    /// </summary>
    public static IEndpointRouteBuilder MapFlashSaleHealthChecks(this IEndpointRouteBuilder app)
    {
        app.MapHealthChecks("/health/live", new HealthCheckOptions
        {
            // Không check nào chạy → 200 miễn process còn nhận được request.
            Predicate = _ => false,
            ResponseWriter = WriteLiveResponse
        })
            .WithTags("Health")
            .AllowAnonymous();

        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains(ReadyTag),

            // Viết ra tường minh thay vì dựa vào default của framework: PRD:650 và spec
            // service-observability đều đòi ĐÚNG 503 khi dependency chết. Degraded → 200 vì
            // degraded nghĩa là còn phục vụ được.
            ResultStatusCodes =
            {
                [HealthStatus.Healthy] = StatusCodes.Status200OK,
                [HealthStatus.Degraded] = StatusCodes.Status200OK,
                [HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable
            },
            ResponseWriter = WriteReadyResponse
        })
            .WithTags("Health")
            .AllowAnonymous();

        return app;
    }

    /// <summary>
    /// Body của readiness: tên từng check + trạng thái, để người on-call biết dependency NÀO
    /// chết mà không phải đọc log. Không ghi <see cref="HealthReportEntry.Exception"/> ra
    /// response — message của nó có thể chứa connection string kèm password.
    /// </summary>
    private static Task WriteReadyResponse(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json";

        var payload = new
        {
            status = report.Status.ToString(),
            totalDurationMs = report.TotalDuration.TotalMilliseconds,
            checks = report.Entries.Select(entry => new
            {
                name = entry.Key,
                status = entry.Value.Status.ToString(),
                durationMs = entry.Value.Duration.TotalMilliseconds
            })
        };

        return context.Response.WriteAsJsonAsync(payload);
    }

    private static Task WriteLiveResponse(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsJsonAsync(new { status = report.Status.ToString() });
    }

    /// <summary>
    /// Dựng AMQP URI từ bốn key <c>RabbitMQ:*</c> mà MassTransit đang dùng, thay vì đòi thêm
    /// một key connection-string thứ hai — hai nguồn cho cùng một broker là hai nguồn có thể
    /// lệch nhau, và probe sẽ báo xanh cho một broker mà app không nói chuyện được.
    /// </summary>
    private static Uri BuildRabbitMqUri(IConfiguration configuration)
    {
        string host = configuration["RabbitMQ:Host"]
            ?? throw new InvalidOperationException(
                "RabbitMQ:Host is not configured — readiness cannot check a broker it has no "
                + "address for");
        string port = configuration["RabbitMQ:Port"] ?? "5672";
        string user = configuration["RabbitMQ:Username"] ?? "guest";
        string password = configuration["RabbitMQ:Password"] ?? "guest";

        return new Uri(
            $"amqp://{Uri.EscapeDataString(user)}:{Uri.EscapeDataString(password)}@{host}:{port}");
    }
}
