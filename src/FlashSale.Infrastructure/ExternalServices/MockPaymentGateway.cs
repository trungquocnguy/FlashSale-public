using System.Collections.Concurrent;
using FlashSale.Application.DTOs;
using FlashSale.Application.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace FlashSale.Infrastructure.ExternalServices;

/// <summary>
/// Mock payment gateway simulate production behavior:
///  - Random delay 100-500ms (network RTT)
///  - Configurable success/fail/timeout rates (appsettings)
///  - Idempotency: cùng idempotencyKey → cùng result (in-memory cache)
///
/// Cache in-memory nên chỉ valid trong 1 process. Đủ cho Phase 2 (chạy 1 instance).
/// </summary>
public class MockPaymentGateway(IConfiguration configuration,
    ILogger<MockPaymentGateway> logger) : IPaymentGateway
{
    private readonly ConcurrentDictionary<string, PaymentResult> _cache = new();
    private readonly PaymentGatewayOptions _options = configuration.GetSection("PaymentGateway").Get<PaymentGatewayOptions>()
        ?? new PaymentGatewayOptions();
    private readonly Random _random = new();

    public void Reload(IDictionary<string, string?> config)
    {
        if (config.TryGetValue("PaymentGateway:SuccessRate", out var sr) && double.TryParse(sr, out var srv))
        {
            _options.SuccessRate = srv;
        }
        if (config.TryGetValue("PaymentGateway:TimeoutRate", out var tr) && double.TryParse(tr, out var trv))
        {
            _options.TimeoutRate = trv;
        }
        if (config.TryGetValue("PaymentGateway:MinDelayMs", out var mi) && int.TryParse(mi, out var miv))
        {
            _options.MinDelayMs = miv;
        }
        if (config.TryGetValue("PaymentGateway:MaxDelayMs", out var ma) && int.TryParse(ma, out var mav))
        {
            _options.MaxDelayMs = mav;
        }
        _cache.Clear(); // reset idempotency cache để mỗi test clean state
    }

    public async Task<PaymentResult> ChargeAsync(PaymentRequest request, CancellationToken cancellationToken = default)
    {
        if (_cache.TryGetValue(request.IdempotencyKey, out var cached))
        {
            logger.LogInformation(
            "Idempotent replay — IdempotencyKey {Key}, returning cached result {Status}",
            request.IdempotencyKey, cached.Status);
            return cached;
        }

        int delayMs = _random.Next(_options.MinDelayMs, _options.MaxDelayMs + 1);
        logger.LogDebug("Simulating gateway delay {DelayMs}ms", delayMs);
        await Task.Delay(delayMs, cancellationToken);

        double dice = _random.NextDouble();
        PaymentResult result;

        if (dice < _options.SuccessRate)
        {
            result = PaymentResult.Successful(
            gatewayRef: $"MOCK-{Guid.NewGuid():N}",
            rawResponse: $"{{\"approved\":true,\"delayMs\":{delayMs}}}");
            logger.LogInformation(
            "Mock gateway SUCCESS — OrderId {OrderId}, Amount {Amount}, GatewayRef {GatewayRef}",
            request.OrderId, request.Amount, result.GatewayRef);
        }
        else if (dice < _options.SuccessRate + _options.TimeoutRate)
        {
            result = PaymentResult.TimedOut("Gateway timeout (simulated)");
            logger.LogWarning(
            "Mock gateway TIMEOUT — OrderId {OrderId}, Amount {Amount}",
            request.OrderId, request.Amount);
        }
        else
        {
            result = PaymentResult.Failed(
            "Card declined (simulated)",
            rawResponse: "{\"approved\":false,\"code\":\"card_declined\"}");
            logger.LogWarning(
            "Mock gateway FAILED — OrderId {OrderId}, Amount {Amount}",
            request.OrderId, request.Amount);
        }

        _cache.TryAdd(request.IdempotencyKey, result);
        return result;
    }

    private sealed class PaymentGatewayOptions
    {
        public double SuccessRate { get; set; } = 0.75;
        public double TimeoutRate { get; set; } = 0.05;
        public int MinDelayMs { get; set; } = 100;
        public int MaxDelayMs { get; set; } = 500;
    }
}
