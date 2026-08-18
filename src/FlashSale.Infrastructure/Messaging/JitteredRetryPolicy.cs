using MassTransit;
using MassTransit.RetryPolicies;

namespace FlashSale.Infrastructure.Messaging;

/// <summary>
/// Retry policy có jitter — PRD P0-8 yêu cầu backoff <c>+ jitter</c>, MassTransit 8.2 không có.
///
/// <para>
/// <b>Vì sao phải tự viết.</b> <c>IRetryConfigurator</c> của MassTransit 8.2.5 chỉ expose
/// <c>None</c> / <c>Immediate</c> / <c>Interval</c> / <c>Intervals</c> / <c>Incremental</c> /
/// <c>Exponential</c> / <c>SetRetryPolicy</c> — quét string trong <c>MassTransit.dll</c> không
/// có một symbol nào chứa "jitter". Nên đường duy nhất là <c>SetRetryPolicy</c> với một
/// <see cref="IRetryPolicy"/> tự cài.
/// </para>
///
/// <para>
/// <b>Vì sao <c>Exponential(...)</c> không phải là jitter.</b> Đo trên assembly thật:
/// <c>ExponentialRetryPolicy.GetRetryInterval(n)</c> trả về CÙNG một giá trị ở mọi lần gọi
/// trên cùng instance (2135ms ×10), và chỉ khác nhau giữa các instance mới
/// (2087/1830/1951/1915/2008…) — nó random <c>_lowInterval</c>/<c>_highInterval</c> MỘT LẦN
/// trong constructor. Một instance policy sống suốt đời bus, nên mọi message fail cùng lúc
/// retry theo đúng một lịch giống nhau: đó chính là lockstep mà jitter phải phá.
/// </para>
///
/// <para>
/// <b>Jitter ở đây là per-attempt, không phải per-instance:</b> <see cref="GetRetryInterval"/>
/// gọi <see cref="Random.Shared"/> mỗi lần, nên hai message fail cùng một millisecond nhận
/// hai offset khác nhau.
/// </para>
///
/// <para>
/// <b>Retry budget không đổi.</b> Đã đo bằng probe trên bus thật: <c>Exponential(retryLimit: 3, …)</c>
/// và policy này với 3 base interval đều cho ĐÚNG 4 attempt (1 lần đầu + 3 retry). Jitter chỉ
/// đổi TIMING, không đổi số lần thử — nếu nó đổi thì task 8.2b đã âm thầm sửa cả DD-3.
/// </para>
/// </summary>
public sealed class JitteredRetryPolicy : IRetryPolicy
{
    private readonly IExceptionFilter _filter;
    private readonly TimeSpan _minInterval;
    private readonly TimeSpan _maxInterval;
    private readonly double _jitterFraction;
    private readonly TimeSpan[] _baseIntervals;

    /// <param name="filter">Exception filter do <c>SetRetryPolicy</c> đưa vào — quyết định
    /// exception nào được retry. Không tự tạo <c>AllExceptionFilter</c> ở đây, vì làm vậy sẽ
    /// bỏ qua mọi <c>Handle&lt;T&gt;</c>/<c>Ignore&lt;T&gt;</c> caller cấu hình.</param>
    /// <param name="minInterval">Sàn cứng sau khi cộng jitter.</param>
    /// <param name="maxInterval">Trần cứng sau khi cộng jitter.</param>
    /// <param name="jitterFraction">Biên độ jitter tính theo tỉ lệ base interval (0.5 = +0…50%).</param>
    /// <param name="baseIntervals">Lịch base; số phần tử CHÍNH LÀ retry limit.</param>
    public JitteredRetryPolicy(
        IExceptionFilter filter,
        TimeSpan minInterval,
        TimeSpan maxInterval,
        double jitterFraction,
        params TimeSpan[] baseIntervals)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(baseIntervals);

        if (baseIntervals.Length == 0)
        {
            throw new ArgumentException(
                "At least one base interval is required — an empty schedule means retryLimit 0.",
                nameof(baseIntervals));
        }

        if (jitterFraction < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(jitterFraction), jitterFraction, "Jitter fraction cannot be negative.");
        }

        if (minInterval > maxInterval)
        {
            throw new ArgumentException(
                $"minInterval ({minInterval}) cannot exceed maxInterval ({maxInterval}).",
                nameof(minInterval));
        }

        _filter = filter;
        _minInterval = minInterval;
        _maxInterval = maxInterval;
        _jitterFraction = jitterFraction;
        _baseIntervals = baseIntervals;
    }

    /// <summary>Số lần retry = số base interval. 3 base interval → 3 retry → 4 attempt.</summary>
    public int RetryLimit => _baseIntervals.Length;

    /// <summary>
    /// Base interval của lần retry thứ <paramref name="retryCount"/> cộng jitter, kẹp trong
    /// [minInterval, maxInterval].
    ///
    /// <para>
    /// Jitter chỉ cộng THÊM (không trừ): trừ sẽ đẩy lần retry đầu xuống dưới 1s của DD-3, tức
    /// là dồn thêm tải vào đúng lúc dependency đang hỏng — ngược mục đích của backoff.
    /// </para>
    /// </summary>
    public TimeSpan GetRetryInterval(int retryCount)
    {
        int index = Math.Clamp(retryCount, 0, _baseIntervals.Length - 1);
        double baseMs = _baseIntervals[index].TotalMilliseconds;
        double jitteredMs = baseMs + (Random.Shared.NextDouble() * _jitterFraction * baseMs);
        double clampedMs = Math.Clamp(jitteredMs, _minInterval.TotalMilliseconds, _maxInterval.TotalMilliseconds);

        return TimeSpan.FromMilliseconds(clampedMs);
    }

    public RetryPolicyContext<T> CreatePolicyContext<T>(T context)
        where T : class, PipeContext
        => new JitteredRetryPolicyContext<T>(this, context);

    public bool IsHandled(Exception exception) => _filter.Match(exception);

    public void Probe(ProbeContext context)
    {
        context.Add("policy", "Jittered");
        context.Add("retryLimit", RetryLimit);
        context.Add("jitterFraction", _jitterFraction);
        context.Add("minInterval", _minInterval);
        context.Add("maxInterval", _maxInterval);
        context.Add("baseIntervals", string.Join(",", _baseIntervals.Select(i => i.TotalMilliseconds)));
    }
}

/// <summary>
/// Policy context cho <see cref="JitteredRetryPolicy"/>. Kế thừa <c>BaseRetryPolicyContext</c>
/// của MassTransit để không phải tự cài đếm attempt / cancellation — chỉ override đúng chỗ
/// tạo retry context.
/// </summary>
public class JitteredRetryPolicyContext<TContext> : BaseRetryPolicyContext<TContext>
    where TContext : class, PipeContext
{
    private readonly JitteredRetryPolicy _policy;

    public JitteredRetryPolicyContext(JitteredRetryPolicy policy, TContext context)
        : base(policy, context)
        => _policy = policy;

    protected override RetryContext<TContext> CreateRetryContext(
        Exception exception, CancellationToken cancellationToken)
        => new JitteredRetryContext<TContext>(_policy, Context, exception, 0, cancellationToken);
}

/// <summary>
/// Retry context: <see cref="Delay"/> được đọc MỘT LẦN cho mỗi attempt, nên mỗi attempt của mỗi
/// message lấy một giá trị jitter riêng.
/// </summary>
public class JitteredRetryContext<TContext> : BaseRetryContext<TContext>, RetryContext<TContext>
    where TContext : class, PipeContext
{
    private readonly JitteredRetryPolicy _policy;

    public JitteredRetryContext(
        JitteredRetryPolicy policy,
        TContext context,
        Exception exception,
        int retryCount,
        CancellationToken cancellationToken)
        : base(context, exception, retryCount, cancellationToken)
        => _policy = policy;

    public override TimeSpan? Delay => _policy.GetRetryInterval(RetryCount);

    public bool CanRetry(Exception exception, out RetryContext<TContext> retryContext)
    {
        retryContext = new JitteredRetryContext<TContext>(
            _policy, Context, exception, RetryCount + 1, CancellationToken);

        return RetryCount + 1 < _policy.RetryLimit && _policy.IsHandled(exception);
    }
}
