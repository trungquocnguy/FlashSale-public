using MassTransit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace FlashSale.Infrastructure.Messaging;

/// <summary>
/// Graceful shutdown cho host có consumer (PRD P0-6, <c>Phase-2_Manual.md:1036-1048</c>):
/// nhận SIGTERM → ngừng nhận message mới → chờ message đang xử lý xong → exit, có TRẦN thời gian.
///
/// <para>
/// <b>Phần lớn cơ chế đã có sẵn trong MassTransit — task này CẤU HÌNH nó, không viết lại.</b>
/// Xác nhận trên chính assembly 8.2.5 đang dùng (không suy đoán từ doc):
/// <c>MassTransitHostedService(IBusDepot, IOptions&lt;MassTransitHostOptions&gt;)</c> là một
/// <c>IHostedService</c> thật, nên <c>Host.StopAsync</c> gọi <c>StopAsync</c> của nó, và nó gọi
/// <c>IBusDepot.Stop</c> → <c>IBusControl.StopAsync</c>. <c>IBusControl.StopAsync</c> dừng mọi
/// receive endpoint (hết nhận delivery mới) rồi chờ consumer đang chạy. Tự viết một cờ
/// "đang drain, đừng nhận nữa" sẽ là bản sao kém hơn của đúng thứ này — và sẽ chỉ chặn được ở
/// tầng ứng dụng trong khi broker vẫn đẩy delivery vào prefetch buffer.
/// </para>
///
/// <para>
/// <b>Cái THIẾU, và là lý do file này tồn tại: cả hai trần đều để mặc định.</b>
/// <c>MassTransitHostOptions.StopTimeout</c> và <c>ConsumerStopTimeout</c> mặc định là
/// <c>null</c> (đọc trực tiếp từ một instance mới: <c>WaitUntilStarted=False,
/// StartTimeout=null, StopTimeout=null, ConsumerStopTimeout=null</c>). <c>StopTimeout = null</c>
/// nghĩa là bus chờ consumer VÔ HẠN, và <c>ConsumerStopTimeout = null</c> nghĩa là
/// <c>ConsumeContext.CancellationToken</c> KHÔNG bao giờ được cancel trong lúc shutdown — một
/// consumer treo không hề nhận được tín hiệu nào để dừng. Yêu cầu "drain phải có trần ~30s"
/// vì thế không được thoả bằng cấu hình mặc định của MassTransit.
/// </para>
///
/// <para>
/// <b>Vì sao ba con số, không phải một.</b>
/// <list type="bullet">
///   <item><see cref="ConsumerCancelTimeout"/> (25s) — mốc SỚM: cancel
///   <c>ConsumeContext.CancellationToken</c> để consumer đang chạy có cơ hội tự kết thúc
///   sạch sẽ (rollback transaction, nhả lock) TRƯỚC khi bị cắt.</item>
///   <item><see cref="DrainTimeout"/> (30s) — trần cứng của bước drain, đúng con số
///   <c>Phase-2_Manual.md:1036-1048</c> nêu. MassTransit yêu cầu nó ≥ ConsumerStopTimeout.</item>
///   <item><see cref="HostShutdownTimeout"/> (35s) — cửa sổ shutdown của .NET host, đặt LỚN HƠN
///   30s có chủ đích. Mặc định của <c>HostOptions.ShutdownTimeout</c> đúng bằng 30s (đọc từ
///   instance mới: <c>00:00:30</c>), tức là trùng khít với DrainTimeout: hai trần cùng hết hạn
///   một lúc thì việc process thoát vì MassTransit drain xong hay vì host cắt ngang trở thành
///   một cuộc đua, và log sẽ khác nhau giữa các lần chạy. Nới host lên 35s làm trần 30s của
///   MassTransit là cái QUYẾT ĐỊNH, còn host chỉ là lưới an toàn phía sau.</item>
/// </list>
/// </para>
///
/// <para>
/// <b>Message chưa xong KHÔNG bị ack — và đó là hành vi của broker, không phải code ở đây.</b>
/// MassTransit ack sau khi <c>Consume</c> trả về thành công. Hết trần mà consumer chưa xong thì
/// không có ack nào được gửi, channel đóng, và RabbitMQ tự requeue mọi delivery còn unacked.
/// Thêm một lệnh nack tường minh vào đây vừa dư vừa nguy hiểm: nack sai thời điểm có thể biến
/// một message ĐÃ xử lý xong (nhưng chưa kịp ack) thành một lần xử lý lại.
/// Idempotency của Worker (PRD P0-3: UNIQUE(user_id, campaign_id) + Lua stock) là thứ bảo đảm
/// lần redeliver đó không tạo order thứ hai.
/// </para>
///
/// <para>
/// Chỉ gọi ở host CÓ consumer (Worker). Api là producer-only — không có gì để drain, và đặt
/// <c>ConsumerStopTimeout</c> ở đó chỉ tạo cấu hình vô nghĩa cho người đọc sau.
/// </para>
/// </summary>
public static class GracefulShutdownExtensions
{
    /// <summary>
    /// Trần cứng của bước drain (<c>Phase-2_Manual.md:1036-1048</c>: "drain timeout: 30s").
    /// <c>public</c> để test assert vào đúng con số production thay vì hardcode lại 30 —
    /// cùng lý do <c>SseEndpoints.HeartbeatInterval</c> là public (task 7.4).
    /// </summary>
    public static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Mốc cancel <c>ConsumeContext.CancellationToken</c>. PHẢI ≤ <see cref="DrainTimeout"/>
    /// (ràng buộc của MassTransit); 5s headroom để consumer kịp dọn dẹp sau khi thấy cancel.
    /// </summary>
    public static readonly TimeSpan ConsumerCancelTimeout = TimeSpan.FromSeconds(25);

    /// <summary>
    /// Cửa sổ shutdown của .NET host. LỚN HƠN <see cref="DrainTimeout"/> có chủ đích —
    /// xem doc-comment của class.
    /// </summary>
    public static readonly TimeSpan HostShutdownTimeout = TimeSpan.FromSeconds(35);

    public static IServiceCollection AddFlashSaleGracefulShutdown(this IServiceCollection services)
    {
        // Trần của bus: dừng receive endpoint rồi chờ consumer, nhưng không chờ mãi.
        services.Configure<MassTransitHostOptions>(options =>
        {
            options.StopTimeout = DrainTimeout;
            options.ConsumerStopTimeout = ConsumerCancelTimeout;
        });

        // Cửa sổ của host phải rộng hơn trần của bus, nếu không host cắt trước khi bus
        // kịp drain xong và "graceful" chỉ còn trên giấy.
        services.Configure<HostOptions>(options => options.ShutdownTimeout = HostShutdownTimeout);

        services.AddHostedService<ShutdownDrainLogger>();

        return services;
    }
}
