using System.Net;
using System.Net.Http.Json;
using FlashSale.Application.DTOs;
using FlashSale.Application.Interfaces;

namespace FlashSale.IntegrationTests.Fixtures;

/// <summary>
/// Primary HTTP handler thay thế cho named client "PaymentService" trong integration test.
///
/// <para>
/// Sau group 4, <c>POST /api/orders/{id}/pay</c> nằm ở Api và gọi gateway qua HttpClient tới
/// <c>PaymentService:BaseUrl</c>. Integration test chỉ dựng Api qua
/// <c>WebApplicationFactory</c> — không có process PaymentService nào lắng nghe cổng đó, nên
/// mọi lần gọi chết với <c>Connection refused</c> và <c>/pay</c> trả 500.
/// </para>
///
/// <para>
/// Handler này đóng vai PaymentService in-process: nhận đúng <c>POST /api/payments/charge</c>,
/// deserialize <see cref="PaymentRequest"/>, gọi <see cref="IPaymentGateway"/> rồi map kết quả
/// sang status code Y HỆT <c>PaymentService/Endpoints/PaymentEndpoints.ChargeAsync</c>:
/// 200 khi success, 402 khi fail/timeout. Giữ đúng contract là điều kiện để test có ý nghĩa —
/// nếu handler trả status khác production thì test xanh mà thật ra sai.
/// </para>
///
/// <para>
/// Nó là PRIMARY handler, nên Polly pipeline (retry → circuit breaker → timeout) của
/// <c>AddResilientPaymentHttpClient</c> vẫn nằm TRƯỚC nó trong chuỗi và vẫn chạy thật.
/// </para>
/// </summary>
internal sealed class InProcessPaymentGatewayHandler(IPaymentGateway gateway) : HttpMessageHandler
{
    private const string ChargePath = "/api/payments/charge";

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        // Chỉ phục vụ đúng route của mock gateway. Route khác trả 404 thay vì im lặng
        // trả 200 — một lời gọi sai đường phải lộ ra trong test, không bị che.
        if (request.Method != HttpMethod.Post
            || !string.Equals(request.RequestUri?.AbsolutePath, ChargePath, StringComparison.Ordinal))
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (request.Content is null)
        {
            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        }

        // Đọc body TRƯỚC và KHÔNG truyền cancellationToken: khi Polly timeout huỷ request,
        // HttpClient dispose request.Content ngay, và một ReadFromJsonAsync đang chờ trên đó
        // sẽ throw ObjectDisposedException("Cannot access a closed Stream") thay vì để
        // TimeoutRejectedException của Polly nổi lên. Exception sai loại khiến circuit breaker
        // không thấy failure nó cần thấy, và /pay trả 500 thay vì 504.
        var paymentRequest = await request.Content
            .ReadFromJsonAsync<PaymentRequest>(CancellationToken.None);

        if (paymentRequest is null)
        {
            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        }

        var result = await gateway.ChargeAsync(paymentRequest, cancellationToken);

        // 200 / 402 — khớp ChargeAsync bên PaymentService. 402 KHÔNG bị Polly tính là
        // failure (ShouldHandle chỉ bắt exception + 5xx), đúng như production: thẻ bị từ
        // chối không phải lỗi của payment service nên không được mở circuit.
        return new HttpResponseMessage(result.Success ? HttpStatusCode.OK : HttpStatusCode.PaymentRequired)
        {
            Content = JsonContent.Create(result)
        };
    }
}
