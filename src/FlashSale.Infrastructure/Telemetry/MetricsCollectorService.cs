using System.Diagnostics.Metrics;
using FlashSale.Application.Interfaces;
using FlashSale.Application.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace FlashSale.Infrastructure.Telemetry;

/// <summary>
/// Background service thu thập queue_depth và stock_remaining từ Redis để expose qua
/// Prometheus (task 12.4).
///
/// <para>
/// ObservableGauge callback chạy mỗi khi Prometheus scrape /metrics (~15s), KHÔNG nên gọi
/// Redis đồng bộ trong callback vì làm chậm scrape. Pattern đúng: background task định kỳ
/// đọc Redis, cache kết quả, callback trả cache.
/// </para>
///
/// <para>
/// Cardinality: số campaign thấp (< 1000), nên emit per-campaign gauge là OK. Nếu lên hàng
/// chục ngàn campaign thì phải aggregate thành global gauge.
/// </para>
/// </summary>
public class MetricsCollectorService : BackgroundService
{
    private readonly IConnectionMultiplexer _redis;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<MetricsCollectorService> _logger;
    private readonly TimeSpan _collectInterval = TimeSpan.FromSeconds(15);

    // Cache metrics values — callback của ObservableGauge đọc từ đây
    private readonly Dictionary<Guid, long> _queueDepthCache = new();
    private readonly Dictionary<Guid, long> _stockRemainingCache = new();
    private readonly object _lock = new();

    // Key dùng CHUNG cho mọi service gọi AddInfrastructure (Api, Worker, PaymentService) —
    // đây chính là tập instance phải giành lease với nhau, không riêng gì Api.
    private const string LeaseKey = "flashsale:metrics:collector:leader";

    // Định danh instance: process ID không đủ (mỗi container process 1 luôn có PID 1), nên
    // ghép hostname (= container ID ngắn dưới Docker) + Guid để chắc chắn không hai instance
    // nào trùng InstanceId ngay cả khi hostname trùng do đặt tên thủ công.
    private readonly string InstanceId =
        $"{Environment.MachineName}:{Guid.NewGuid():N}";

    /// <summary>
    /// <c>IServiceScopeFactory</c>, KHÔNG inject <c>ICampaignRepository</c> trực tiếp:
    /// <c>BackgroundService</c> là singleton, còn repository là scoped (nó giữ DbContext).
    /// Inject thẳng làm <c>builder.Build()</c> throw
    /// <c>"Cannot consume scoped service ... from singleton"</c> khi DI validation bật —
    /// tức là Api KHÔNG start được ở Development. Test không bắt được vì environment
    /// Testing tắt validate scopes.
    /// </summary>
    public MetricsCollectorService(
        IConnectionMultiplexer redis,
        IServiceScopeFactory scopeFactory,
        ILogger<MetricsCollectorService> logger)
    {
        _redis = redis;
        _scopeFactory = scopeFactory;
        _logger = logger;

        // Gauge đăng ký Ở ĐÂY, không ở FlashSaleMetrics: callback của ObservableGauge cố định
        // lúc tạo instrument và KHÔNG thể thay sau đó, nên một placeholder `() => 0L` khai
        // trước ở static field không bao giờ "được override" — nó chỉ tạo thêm một series cùng
        // tên metric mà vĩnh viễn báo 0, nằm cạnh series thật.
        var meter = new Meter(FlashSaleMetrics.ApiMeterName);

        meter.CreateObservableGauge(
            name: "flashsale_queue_depth",
            observeValues: ObserveQueueDepth,
            unit: "requests",
            description: "Number of queue requests awaiting processing per campaign");

        meter.CreateObservableGauge(
            name: "flashsale_stock_remaining",
            observeValues: ObserveStockRemaining,
            unit: "units",
            description: "Stock remaining across all shards per campaign");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "MetricsCollectorService started — instance {InstanceId}", InstanceId);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Chỉ instance giữ lease mới thu. Xem TryAcquireLeadershipAsync để biết vì
                // sao gauge per-campaign KHÔNG được emit từ mọi instance.
                if (await TryAcquireLeadershipAsync(stoppingToken))
                {
                    await CollectMetricsAsync(stoppingToken);
                }
                else
                {
                    // Không phải leader: xoá cache để callback của ObservableGauge không còn
                    // measurement nào để trả. Giữ lại cache cũ sẽ khiến instance này tiếp tục
                    // publish số liệu đóng băng từ lần cuối nó làm leader — Prometheus thấy
                    // một series không bao giờ đổi và không có cách nào biết nó đã cũ.
                    ClearCaches();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error collecting metrics");
            }

            await Task.Delay(_collectInterval, stoppingToken);
        }

        _logger.LogInformation("MetricsCollectorService stopped");
    }

    /// <summary>
    /// Lease qua Redis <c>SET NX EX</c> để đúng MỘT instance thu gauge per-campaign.
    ///
    /// <para>
    /// Vì sao cần: service này được register trong <c>AddInfrastructure</c>, mà
    /// <c>AddInfrastructure</c> được gọi bởi Api, Worker và PaymentService. Với 3 Api đang
    /// chạy, cả 3 đều emit <c>flashsale_queue_depth</c> cho cùng một campaign — đo trên stack
    /// thật: mỗi instance 2 series cho 2 campaign, tổng 6 series cho 2 campaign. Prometheus
    /// gộp theo tên + label, nên một câu <c>sum()</c> trả về gấp 3 giá trị thật.
    /// </para>
    ///
    /// <para>
    /// Đây là gauge mô tả trạng thái TOÀN HỆ THỐNG (độ sâu queue, stock còn lại của một
    /// campaign), không phải số liệu của riêng instance — khác hẳn counter/histogram, thứ
    /// đúng khi mỗi instance tự đếm phần của mình rồi Prometheus cộng lại.
    /// </para>
    ///
    /// <para>
    /// TTL gấp đôi chu kỳ thu: đủ để leader hiện tại gia hạn trước khi hết hạn, và đủ ngắn
    /// để một leader chết không giữ lease quá một chu kỳ. Lease mất thì instance khác giành
    /// được ở vòng kế tiếp — trong khoảng đó gauge trống, chấp nhận được vì thà thiếu điểm
    /// đo hơn là có số liệu sai.
    /// </para>
    /// </summary>
    private async Task<bool> TryAcquireLeadershipAsync(CancellationToken ct)
    {
        try
        {
            var db = _redis.GetDatabase();
            var ttl = _collectInterval * 2;

            // NX: chỉ set khi key chưa có → chỉ một instance thắng.
            if (await db.StringSetAsync(LeaseKey, InstanceId, ttl, When.NotExists))
            {
                return true;
            }

            // Đã có leader. Nếu chính mình thì gia hạn — KeepTtl=false để TTL được đẩy lại
            // từ đầu, nếu không lease sẽ hết hạn giữa lúc leader vẫn sống và gauge nhảy
            // sang instance khác mỗi chu kỳ.
            var holder = await db.StringGetAsync(LeaseKey);
            if (holder == InstanceId)
            {
                await db.StringSetAsync(LeaseKey, InstanceId, ttl);
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            // Redis lỗi → KHÔNG thu. Fail-closed ở đây là đúng hướng: mất điểm đo trong lúc
            // Redis hỏng là vô hại, còn để mọi instance cùng thu thì số liệu sai theo số
            // instance — và không ai nhận ra vì dashboard vẫn có dữ liệu.
            _logger.LogWarning(ex, "Metrics leadership check failed — skipping this cycle");
            return false;
        }
    }

    private void ClearCaches()
    {
        lock (_lock)
        {
            _queueDepthCache.Clear();
            _stockRemainingCache.Clear();
        }
    }

    private async Task CollectMetricsAsync(CancellationToken ct)
    {
        // Scope mới mỗi lần thu — ICampaignRepository là scoped (giữ DbContext), không được
        // giữ một scope sống suốt đời BackgroundService.
        using var scope = _scopeFactory.CreateScope();
        var campaignRepo = scope.ServiceProvider.GetRequiredService<ICampaignRepository>();

        var campaigns = await campaignRepo.GetActiveCampaignsAsync(ct);
        if (campaigns.Count == 0)
        {
            return;
        }

        var db = _redis.GetDatabase();
        var newQueueDepth = new Dictionary<Guid, long>();
        var newStockRemaining = new Dictionary<Guid, long>();

        foreach (var campaign in campaigns)
        {
            // Queue depth: seq - done
            var seqKey = $"queue:seq:{campaign.Id}";
            var doneKey = $"queue:done:{campaign.Id}";

            var seq = await db.StringGetAsync(seqKey);
            var done = await db.StringGetAsync(doneKey);

            long seqVal = seq.HasValue ? (long)seq : 0;
            long doneVal = done.HasValue ? (long)done : 0;
            long depth = Math.Max(0, seqVal - doneVal);

            newQueueDepth[campaign.Id] = depth;

            // Stock remaining: sum across shards.
            // Key PHẢI khớp RedisStockService.GetShardKey ("stock:{campaignId}:shard:{i}")
            // — form cũ ở đây ("stock:shard:{campaignId}:{i}") đảo hai segment, nên đọc
            // một key không ai ghi vào và luôn báo 0. Không lỗi, không exception, chỉ là
            // dashboard hiện stock_remaining = 0 suốt campaign.
            long totalStock = 0;
            for (int i = 0; i < campaign.ShardCount; i++)
            {
                var stockKey = $"stock:{campaign.Id}:shard:{i}";
                var stock = await db.StringGetAsync(stockKey);
                if (stock.HasValue)
                {
                    totalStock += (long)stock;
                }
            }

            newStockRemaining[campaign.Id] = Math.Max(0, totalStock);
        }

        // Atomic update cache
        lock (_lock)
        {
            _queueDepthCache.Clear();
            _stockRemainingCache.Clear();
            foreach (var kvp in newQueueDepth)
            {
                _queueDepthCache[kvp.Key] = kvp.Value;
            }
            foreach (var kvp in newStockRemaining)
            {
                _stockRemainingCache[kvp.Key] = kvp.Value;
            }
        }
    }

    private IEnumerable<Measurement<long>> ObserveQueueDepth()
    {
        lock (_lock)
        {
            foreach (var kvp in _queueDepthCache)
            {
                yield return new Measurement<long>(
                    kvp.Value,
                    new KeyValuePair<string, object?>(FlashSaleMetrics.CampaignLabel, kvp.Key.ToString()));
            }
        }
    }

    private IEnumerable<Measurement<long>> ObserveStockRemaining()
{
        lock (_lock)
        {
            foreach (var kvp in _stockRemainingCache)
            {
                yield return new Measurement<long>(
                    kvp.Value,
                    new KeyValuePair<string, object?>(FlashSaleMetrics.CampaignLabel, kvp.Key.ToString()));
            }
        }
    }
}
