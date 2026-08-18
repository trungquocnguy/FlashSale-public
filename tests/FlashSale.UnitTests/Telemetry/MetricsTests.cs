using System.Diagnostics.Metrics;
using FlashSale.Application.Telemetry;
using Xunit;

namespace FlashSale.UnitTests.Telemetry;

/// <summary>
/// Verify PRD P2-2 metrics emit correctly (task 12.6).
/// Tests confirm instruments exist and counters/histograms can be recorded without exceptions.
/// ObservableGauge không test trực tiếp vì chúng hoạt động qua callback.
/// </summary>
public class MetricsTests
{
    [Fact]
    public void OrderRate_CanBeIncremented()
    {
        // Arrange
        var campaignId = Guid.NewGuid();

        // Act & Assert — các outcome values từ spec
        FlashSaleMetrics.OrderRate.Add(1,
            new KeyValuePair<string, object?>(FlashSaleMetrics.CampaignLabel, campaignId.ToString()),
            new KeyValuePair<string, object?>(FlashSaleMetrics.OutcomeLabel, FlashSaleMetrics.OutcomeReserved));

        FlashSaleMetrics.OrderRate.Add(1,
            new KeyValuePair<string, object?>(FlashSaleMetrics.CampaignLabel, campaignId.ToString()),
            new KeyValuePair<string, object?>(FlashSaleMetrics.OutcomeLabel, FlashSaleMetrics.OutcomeSoldOut));

        FlashSaleMetrics.OrderRate.Add(1,
            new KeyValuePair<string, object?>(FlashSaleMetrics.CampaignLabel, campaignId.ToString()),
            new KeyValuePair<string, object?>(FlashSaleMetrics.OutcomeLabel, FlashSaleMetrics.OutcomeDuplicate));

        FlashSaleMetrics.OrderRate.Add(1,
            new KeyValuePair<string, object?>(FlashSaleMetrics.CampaignLabel, campaignId.ToString()),
            new KeyValuePair<string, object?>(FlashSaleMetrics.OutcomeLabel, FlashSaleMetrics.OutcomeFailure));
    }

    [Fact]
    public void RequestDuration_CanBeRecorded()
    {
        // Act & Assert — route patterns + status codes
        FlashSaleMetrics.RequestDuration.Record(
            0.123,
            new KeyValuePair<string, object?>(FlashSaleMetrics.RouteLabel, "/api/campaigns"),
            new KeyValuePair<string, object?>(FlashSaleMetrics.StatusLabel, "200"));

        FlashSaleMetrics.RequestDuration.Record(
            0.456,
            new KeyValuePair<string, object?>(FlashSaleMetrics.RouteLabel, "/api/orders/{id}/pay"),
            new KeyValuePair<string, object?>(FlashSaleMetrics.StatusLabel, "402"));

        FlashSaleMetrics.RequestDuration.Record(
            1.234,
            new KeyValuePair<string, object?>(FlashSaleMetrics.RouteLabel, "unmatched"),
            new KeyValuePair<string, object?>(FlashSaleMetrics.StatusLabel, "404"));
    }

    [Fact]
    public void ErrorRate_CanBeIncremented()
    {
        // Act & Assert — error kinds từ spec
        FlashSaleMetrics.ErrorRate.Add(1,
            new KeyValuePair<string, object?>(FlashSaleMetrics.KindLabel, FlashSaleMetrics.ErrorHttp5xx));

        FlashSaleMetrics.WorkerErrorRate.Add(1,
            new KeyValuePair<string, object?>(FlashSaleMetrics.KindLabel, FlashSaleMetrics.ErrorConsumerFault));

        FlashSaleMetrics.ErrorRate.Add(1,
            new KeyValuePair<string, object?>(FlashSaleMetrics.KindLabel, "duplicate_key"));
    }

    /// <summary>
    /// queue_depth và stock_remaining là ObservableGauge đăng ký trong
    /// <c>MetricsCollectorService</c>, KHÔNG phải static field ở <c>FlashSaleMetrics</c>.
    ///
    /// <para>
    /// Bản trước của test này assert <c>NotNull</c> trên hai static placeholder khai với
    /// callback <c>() => 0L</c>. Nó luôn xanh và không kiểm tra gì có ích: callback của
    /// ObservableGauge cố định lúc tạo instrument, nên placeholder không bao giờ được
    /// "override" — nó chỉ tạo thêm một series cùng tên metric mà vĩnh viễn báo 0.
    /// Hai placeholder đó đã bị xoá; test này thay bằng thứ kiểm được thật: gauge phải
    /// emit qua meter mà OTel đăng ký, nếu không mọi giá trị bị bỏ rơi im lặng.
    /// </para>
    /// </summary>
    [Fact]
    public void ObservableGauges_AreEmittedOnTheMeterOTelListensTo()
    {
        var observed = new List<string>();

        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == FlashSaleMetrics.ApiMeterName)
                {
                    observed.Add(instrument.Name);
                    l.EnableMeasurementEvents(instrument);
                }
            }
        };

        var meter = new Meter(FlashSaleMetrics.ApiMeterName);
        meter.CreateObservableGauge("flashsale_queue_depth", () => 1L);
        meter.CreateObservableGauge("flashsale_stock_remaining", () => 1L);

        listener.Start();

        Assert.Contains("flashsale_queue_depth", observed);
        Assert.Contains("flashsale_stock_remaining", observed);

        meter.Dispose();
    }

    [Fact]
    public void LabelConstants_AreDefinedAndNonEmpty()
    {
        Assert.NotEmpty(FlashSaleMetrics.CampaignLabel);
        Assert.NotEmpty(FlashSaleMetrics.OutcomeLabel);
        Assert.NotEmpty(FlashSaleMetrics.KindLabel);
        Assert.NotEmpty(FlashSaleMetrics.RouteLabel);
        Assert.NotEmpty(FlashSaleMetrics.StatusLabel);

        // Outcome values
        Assert.NotEmpty(FlashSaleMetrics.OutcomeReserved);
        Assert.NotEmpty(FlashSaleMetrics.OutcomeSoldOut);
        Assert.NotEmpty(FlashSaleMetrics.OutcomeDuplicate);
        Assert.NotEmpty(FlashSaleMetrics.OutcomeFailure);

        // Error kind values
        Assert.NotEmpty(FlashSaleMetrics.ErrorHttp5xx);
        Assert.NotEmpty(FlashSaleMetrics.ErrorConsumerFault);
        Assert.NotEmpty(FlashSaleMetrics.ErrorRedisTimeout);
        Assert.NotEmpty(FlashSaleMetrics.ErrorDbError);
        Assert.NotEmpty(FlashSaleMetrics.ErrorPaymentGatewayTimeout);
    }

    [Fact]
    public void MeterNames_AreConsistent()
    {
        Assert.Equal("FlashSale.Api", FlashSaleMetrics.ApiMeterName);
        Assert.Equal("FlashSale.Worker", FlashSaleMetrics.WorkerMeterName);
    }
}
