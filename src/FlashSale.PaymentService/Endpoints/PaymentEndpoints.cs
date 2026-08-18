using FlashSale.Application.DTOs;
using FlashSale.Application.Interfaces;

namespace FlashSale.PaymentService.Endpoints;

/// <summary>
/// Mock payment gateway (design.md Decision 2B, <c>Implementing.md</c> §C5).
///
/// <para>
/// Chỉ còn duy nhất <c>POST /api/payments/charge</c>, delegate thẳng tới
/// <see cref="IPaymentGateway"/> (<c>MockPaymentGateway</c>). Hai handler order-domain
/// (<c>/api/orders/{id}/pay</c>, <c>GET /api/orders/{orderId}</c>) đã dời sang
/// <c>FlashSale.Api/Endpoints/PaymentEndpoints.cs</c> — PaymentService không còn resolve
/// <see cref="IOrderRepository"/> hay <c>PaymentProcessingService</c>
/// (không được register trong <c>Program.cs</c> của service này), và không còn route
/// <c>/api/orders/**</c> nào.
/// </para>
/// </summary>
public static class PaymentEndpoints
{
    private sealed class Marker;

    public static void MapPaymentEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/payments").WithTags("Payments");

        group.MapPost("/charge", ChargeAsync)
            .WithName("ChargePayment")
            .WithSummary("Charge a payment against an order (idempotent by IdempotencyKey)")
            .Produces<PaymentResult>(StatusCodes.Status200OK)
            .Produces<PaymentResult>(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status400BadRequest);
    }

    private static async Task<IResult> ChargeAsync(
        PaymentRequest request,
        IPaymentGateway gateway,
        ILogger<Marker> logger,
        CancellationToken cancellationToken)
    {
        if (request.OrderId == Guid.Empty || request.Amount <= 0
            || string.IsNullOrWhiteSpace(request.IdempotencyKey)
            || request.AttemptNumber <= 0)
        {
            return Results.BadRequest(new { error = "Invalid payment request" });
        }

        logger.LogInformation(
            "Charge request — OrderId {OrderId}, Amount {Amount}, IdempotencyKey {Key}",
            request.OrderId, request.Amount, request.IdempotencyKey);

        var result = await gateway.ChargeAsync(request, cancellationToken);

        // 402 Payment Required khi gateway trả fail/timeout — semantically correct,
        // tránh nhầm với 200 (retry logic ở Api dựa vào status code này).
        return result.Success
            ? Results.Ok(result)
            : Results.Json(result, statusCode: StatusCodes.Status402PaymentRequired);
    }
}
