using System.Security.Claims;
using FlashSale.Application.DTOs;
using FlashSale.Application.Interfaces;
using FlashSale.Application.Services;
using FlashSale.Domain.Enums;
using FlashSale.Infrastructure.Extensions;
using PaymentAttemptStatus = FlashSale.Domain.Enums.PaymentAttemptStatus;

namespace FlashSale.Api.Endpoints;

/// <summary>
/// Order payment orchestration (design.md Decision 2B, <c>Implementing.md</c> §E1, PRD:629).
///
/// <para>
/// Hai handler này trước đây nằm trong <c>FlashSale.PaymentService</c>, nơi DI container
/// KHÔNG register <see cref="IOrderRepository"/> lẫn <see cref="PaymentProcessingService"/>
/// — gọi tới là chết ngay lúc resolve dependency. Api mới là chỗ đúng: nó đã có DB, Redis,
/// repositories và <see cref="PaymentProcessingService"/> qua <c>AddInfrastructure</c>.
/// </para>
///
/// <para>
/// Ranh giới: Api orchestrate (order state, SAGA, gọi gateway qua HttpClient);
/// PaymentService chỉ còn <c>POST /api/payments/charge</c> (mock gateway).
/// Route ngoài <c>POST /api/orders/{id}/pay</c> giữ nguyên đường dẫn và response shape
/// so với bản cũ — client không phải đổi gì.
/// </para>
/// </summary>
public static class PaymentEndpoints
{
    private sealed class Marker;

    /// <summary>
    /// Tên named HttpClient đã đăng ký ở <c>AddResilientPaymentHttpClient</c> (Polly:
    /// retry → circuit breaker → timeout). Lấy từ hằng số của chính extension đó thay vì
    /// gõ lại chuỗi "PaymentService" — lệch tên thì <c>CreateClient</c> trả về client
    /// không có BaseAddress lẫn resilience pipeline, và lỗi chỉ lộ ra lúc runtime.
    /// </summary>
    private const string PaymentClientName = PaymentClientExtensions.ClientName;

    public static void MapPaymentEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/orders").WithTags("Payments");

        group.MapPost("/{orderId:guid}/pay", PayAsync)
            .WithName("PayOrder")
            .WithSummary("Submit payment for a reserved order")
            .RequireAuthorization()
            .Produces<OrderPaymentResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status504GatewayTimeout);

        group.MapGet("/{orderId:guid}", GetOrderAsync)
            .WithName("GetOrder")
            .WithSummary("Get order status")
            .RequireAuthorization()
            .Produces<OrderDto>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> PayAsync(
    Guid orderId,
    ClaimsPrincipal user,
    IOrderRepository orderRepo,
    IHttpClientFactory httpClientFactory,
    PaymentProcessingService paymentService,
    ILogger<Marker> logger,
    CancellationToken cancellationToken)
    {
        if (!TryExtractUserId(user, out Guid userId))
        {
            return Results.BadRequest(new { error = "Invalid user identity" });
        }

        var order = await orderRepo.GetByIdForUpdateAsync(orderId);
        if (order is null)
        {
            return Results.NotFound(new { error = "Order not found" });
        }

        if (order.UserId != userId)
        {
            logger.LogWarning("User {UserId} tried to pay order {OrderId} belonging to another user", userId, orderId);
            return Results.Json(new { error = "Forbidden" }, statusCode: StatusCodes.Status403Forbidden);
        }

        if (order.Status == OrderStatus.Confirmed)
        {
            return Results.Ok(new OrderPaymentResponse(orderId, OrderStatus.Confirmed.ToString(), "Already confirmed"));
        }

        if (order.Status == OrderStatus.Cancelled)
        {
            return Results.BadRequest(new { error = $"Order already {order.Status}" });
        }

        if (order.IsExpired())
        {
            return Results.BadRequest(new { error = "Order expired" });
        }

        if (!order.CanTransitionTo(OrderStatus.Paying))
        {
            return Results.BadRequest(new { error = $"Cannot pay order in {order.Status} status" });
        }

        // 1. RESERVED → PAYING + INSERT transition
        int attemptNumber = order.IncrementPaymentAttempt();
        var transition = order.TransitionTo(OrderStatus.Paying, "user", $"Payment attempt #{attemptNumber}");
        await orderRepo.ApplyTransitionAsync(order, transition);

        // 2. Call Payment Service (Polly bọc HttpClient ở AddResilientPaymentHttpClient)
        var httpClient = httpClientFactory.CreateClient(PaymentClientName);
        var paymentRequest = new PaymentRequest(
                                OrderId: order.Id,
                                Amount: order.LockedPrice,
                                IdempotencyKey: $"{order.Id}:{attemptNumber}",
                                AttemptNumber: attemptNumber);

        PaymentResult? paymentResult;
        try
        {
            var response = await httpClient.PostAsJsonAsync(
                "/api/payments/charge", paymentRequest, cancellationToken);
            paymentResult = await response.Content.ReadFromJsonAsync<PaymentResult>(cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Payment call failed for Order {OrderId} — triggering SAGA compensation", order.Id);
            paymentResult = PaymentResult.TimedOut("Payment service unreachable");
        }

        paymentResult ??= PaymentResult.Failed("Empty payment response");

        // 3. Process result (confirm hoặc SAGA compensation)
        var outcome = await paymentService.HandleResultAsync(order, paymentRequest, paymentResult, cancellationToken);

        if (outcome.Success)
        {
            return Results.Ok(new OrderPaymentResponse(orderId, OrderStatus.Confirmed.ToString(), outcome.Message));
        }

        // Phân biệt business failure (402) vs infrastructure failure (502/504)
        int statusCode = paymentResult.Status switch
        {
            PaymentAttemptStatus.Failed => StatusCodes.Status402PaymentRequired,  // Card declined, insufficient funds, etc.
            PaymentAttemptStatus.Timeout => StatusCodes.Status504GatewayTimeout,  // Gateway unreachable/timeout
            _ => StatusCodes.Status500InternalServerError
        };

        return Results.Json(
            new OrderPaymentResponse(orderId, OrderStatus.Cancelled.ToString(), outcome.Message),
            statusCode: statusCode);
    }

    private static async Task<IResult> GetOrderAsync(
    Guid orderId,
    ClaimsPrincipal user,
    IOrderRepository orderRepo)
    {
        if (!TryExtractUserId(user, out var userId))
        {
            return Results.BadRequest(new { error = "Invalid user identity" });
        }

        var order = await orderRepo.GetByIdAsync(orderId);
        if (order is null || order.UserId != userId)
        {
            return Results.NotFound(new { error = "Order not found" });
        }

        return Results.Ok(new OrderDto(
            order.Id, order.Status.ToString(), order.LockedPrice,
            order.ExpiresAt, order.ConfirmedAt, order.CancelledAt, order.CancelReason));
    }

    private static bool TryExtractUserId(ClaimsPrincipal user, out Guid userId)
    {
        string? claim = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub");
        return Guid.TryParse(claim, out userId);
    }

    public sealed record OrderPaymentResponse(Guid OrderId, string Status, string Message);

    public sealed record OrderDto(
        Guid Id,
        string Status,
        decimal LockedPrice,
        DateTimeOffset ExpiresAt,
        DateTimeOffset? ConfirmedAt,
        DateTimeOffset? CancelledAt,
        string? CancelReason);
}
