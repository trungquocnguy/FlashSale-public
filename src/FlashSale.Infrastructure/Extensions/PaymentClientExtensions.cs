using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.CircuitBreaker;
using Polly.Retry;
using Polly.Timeout;

namespace FlashSale.Infrastructure.Extensions;

public static class PaymentClientExtensions
{
    public const string ClientName = "PaymentService";

    /// <summary>
    /// Register HttpClient "PaymentService" với Polly v8 pipeline.
    /// Thứ tự chạy: Retry -> CircuitBreaker -> Timeout -> HTTP call.
    /// Retry ở ngoài cùng nên nó có thể retry lại toàn bộ HTTP attempt.
    /// Timeout ở trong cùng nên timeout áp dụng cho từng attempt.
    /// </summary>
    public static IServiceCollection AddResilientPaymentHttpClient(
        this IServiceCollection services,          // Extension method cho IServiceCollection
        IConfiguration configuration)             // Dùng để đọc config từ appsettings/env
    {
        var baseUrl = configuration["PaymentService:BaseUrl"] // Lấy URL PaymentService
            ?? throw new InvalidOperationException("PaymentService:BaseUrl is not configured"); // Thiếu URL thì app fail sớm

        var timeoutSeconds = int.TryParse(configuration["PaymentService:TimeoutSeconds"], out var ts)
            ? ts : 10; // Timeout mỗi HTTP attempt, default 10s

        var maxRetries = int.TryParse(configuration["PaymentService:Retry:MaxRetries"], out var mr)
            ? mr : 2; // Số lần retry thêm, default 2

        var initialDelayMs = int.TryParse(configuration["PaymentService:Retry:InitialDelayMs"], out var id)
            ? id : 1000; // Delay ban đầu trước khi retry, default 1000ms

        var cbFailureThreshold = int.TryParse(configuration["PaymentService:CircuitBreaker:FailureThreshold"], out var ft)
            ? ft : 5; // Thực chất dùng làm MinimumThroughput, không phải đúng nghĩa "5 failures"

        var cbSamplingSeconds = int.TryParse(configuration["PaymentService:CircuitBreaker:SamplingDurationSeconds"], out var sd)
            ? sd : 30; // Khoảng thời gian circuit breaker dùng để đo lỗi

        var cbBreakSeconds = int.TryParse(configuration["PaymentService:CircuitBreaker:BreakDurationSeconds"], out var bd)
            ? bd : 30; // Circuit mở trong bao lâu trước khi thử lại

        services.AddHttpClient(ClientName, client => // Đăng ký named HttpClient
        {
            client.BaseAddress = new Uri(baseUrl); // Set base URL cho PaymentService
            client.DefaultRequestHeaders.Add("Accept", "application/json"); // Nói rằng client muốn nhận JSON
        })
        .AddResilienceHandler(ClientName, (builder, ctx) => // Gắn Polly resilience pipeline vào HttpClient
        {
            builder.AddRetry(new HttpRetryStrategyOptions() // Strategy 1: Retry, nằm ngoài cùng
            {
                MaxRetryAttempts = maxRetries, // Retry tối đa maxRetries lần
                BackoffType = DelayBackoffType.Exponential, // Delay tăng dần: 1s, 2s, 4s...
                UseJitter = true, // Thêm random nhẹ để tránh nhiều request retry cùng lúc
                Delay = TimeSpan.FromMilliseconds(initialDelayMs), // Delay ban đầu trước lần retry đầu tiên

                ShouldHandle = new PredicateBuilder<HttpResponseMessage>() // Định nghĩa lỗi nào được retry
                    .Handle<HttpRequestException>() // Retry khi lỗi network, DNS, connection...
                    .Handle<TimeoutRejectedException>() // Retry khi bị Polly timeout
                    .HandleResult(r => (int)r.StatusCode >= 500), // Retry khi PaymentService trả 5xx

                OnRetry = args => // Callback chạy mỗi lần chuẩn bị retry
                {
                    var logger = ctx.ServiceProvider.GetRequiredService<ILogger<PaymentHttpClientMarker>>(); // Lấy logger

                    logger.LogWarning(
                        "PaymentService retry #{Attempt} after {Delay}ms — Outcome {Outcome}",
                        args.AttemptNumber, // Lần retry thứ mấy
                        args.RetryDelay.TotalMilliseconds, // Sẽ chờ bao nhiêu ms trước khi retry
                        args.Outcome.Exception?.Message // Nếu lỗi là exception thì log message
                            ?? args.Outcome.Result?.StatusCode.ToString()); // Nếu lỗi là HTTP status thì log status code

                    return ValueTask.CompletedTask; // Kết thúc callback
                }
            });

            builder.AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions // Strategy 2: Circuit breaker, nằm giữa
            {
                FailureRatio = 0.5, // Nếu >= 50% request fail thì có thể mở circuit
                MinimumThroughput = cbFailureThreshold, // Cần ít nhất N request trong sampling window mới xét
                SamplingDuration = TimeSpan.FromSeconds(cbSamplingSeconds), // Cửa sổ đo lỗi, ví dụ 30s
                BreakDuration = TimeSpan.FromSeconds(cbBreakSeconds), // Mở circuit trong bao lâu, ví dụ 30s

                ShouldHandle = new PredicateBuilder<HttpResponseMessage>() // Định nghĩa lỗi nào được tính là failure
                    .Handle<HttpRequestException>() // Tính network error là failure
                    .Handle<TimeoutRejectedException>() // Tính timeout là failure
                    .HandleResult(r => (int)r.StatusCode >= 500), // Tính HTTP 5xx là failure

                OnOpened = args => // Chạy khi circuit chuyển sang Open
                {
                    var logger = ctx.ServiceProvider.GetRequiredService<ILogger<PaymentHttpClientMarker>>(); // Lấy logger

                    logger.LogError(
                        "Circuit OPENED for PaymentService — Break for {Duration}s",
                        args.BreakDuration.TotalSeconds); // Log thời gian circuit sẽ mở

                    return ValueTask.CompletedTask; // Kết thúc callback
                },

                OnClosed = args => // Chạy khi circuit đóng lại
                {
                    var logger = ctx.ServiceProvider.GetRequiredService<ILogger<PaymentHttpClientMarker>>(); // Lấy logger

                    logger.LogInformation("Circuit CLOSED for PaymentService"); // PaymentService được coi là ổn lại

                    return ValueTask.CompletedTask; // Kết thúc callback
                },

                OnHalfOpened = args => // Chạy khi circuit chuyển sang HalfOpen
                {
                    var logger = ctx.ServiceProvider.GetRequiredService<ILogger<PaymentHttpClientMarker>>(); // Lấy logger

                    logger.LogInformation("Circuit HALF-OPEN for PaymentService"); // Cho thử một vài request test

                    return ValueTask.CompletedTask; // Kết thúc callback
                }
            });

            builder.AddTimeout(TimeSpan.FromSeconds(timeoutSeconds)); // Strategy 3: Timeout, nằm trong cùng, áp dụng cho từng attempt
        });

        return services; // Trả lại IServiceCollection để chaining tiếp
    }

    private sealed class PaymentHttpClientMarker;
}
