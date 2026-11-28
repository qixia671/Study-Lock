using System.Diagnostics;

namespace StudyLock.Core.Time;

/// <summary>时间源抽象，方便单元测试注入假时钟。</summary>
public interface IClock
{
    /// <summary>系统墙钟（用户随时可以改）。</summary>
    DateTimeOffset UtcNow { get; }

    /// <summary>单调计时（进程/机器运行时间），不受改系统时间影响。</summary>
    long MonotonicMs { get; }
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

    public long MonotonicMs => (long)(Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency));
}

/// <summary>测试用可控时钟。</summary>
public sealed class ManualClock : IClock
{
    private DateTimeOffset _now;
    private long _mono;

    public ManualClock(DateTimeOffset start, long monoStart = 1_000_000)
    {
        _now = start;
        _mono = monoStart;
    }

    public DateTimeOffset UtcNow => _now;

    public long MonotonicMs => _mono;

    public void Advance(TimeSpan span)
    {
        _now = _now.Add(span);
        _mono += (long)span.TotalMilliseconds;
    }

    /// <summary>只改墙钟、不动单调计时——模拟用户修改系统时间。</summary>
    public void SetWallClock(DateTimeOffset value) => _now = value;

    public void AdvanceMonotonicOnly(TimeSpan span) => _mono += (long)span.TotalMilliseconds;
}

public enum ClockAnomalyKind
{
    None = 0,
    RolledBack = 1,
    JumpedForward = 2,
    MonotonicReset = 3,
}

public sealed record ClockAnomaly(ClockAnomalyKind Kind, TimeSpan Delta, string Detail)
{
    public bool IsTamper => Kind is ClockAnomalyKind.RolledBack or ClockAnomalyKind.JumpedForward;
}

/// <summary>
/// 时间守卫：识别系统时间被往回调、被大幅往前跳。
/// 原则是"宁可延长，绝不缩短"——所有短倒计时用单调计时递减，
/// 墙钟只用来发现篡改和判断日历型到期日。
/// </summary>
public sealed class TimeGuard
{
    public static readonly TimeSpan RollbackTolerance = TimeSpan.FromMinutes(2);

    public static readonly TimeSpan ForwardTolerance = TimeSpan.FromMinutes(15);

    private long _lastMonoMs = -1;

    private DateTimeOffset _lastWall;

    private DateTimeOffset? _networkUtc;

    private long _networkMonoMs = -1;

    private bool _initialized;

    public TimeGuard(DateTimeOffset highWaterUtc)
    {
        HighWaterUtc = highWaterUtc;
    }

    /// <summary>见过的最大墙钟时间，落库后可在重启后继续比较。</summary>
    public DateTimeOffset HighWaterUtc { get; private set; }

    public bool HasNetworkSample => _networkUtc is not null;

    /// <summary>注入一次网络校时结果。</summary>
    public void ApplyNetworkSample(DateTimeOffset networkUtc, long monoNowMs)
    {
        _networkUtc = networkUtc;
        _networkMonoMs = monoNowMs;
        if (networkUtc > HighWaterUtc)
        {
            HighWaterUtc = networkUtc;
        }
    }

    /// <summary>根据最近一次网络校时推算"现在的真实时间"。</summary>
    public DateTimeOffset? EstimateNetworkNow(long monoNowMs)
    {
        if (_networkUtc is null || _networkMonoMs < 0)
        {
            return null;
        }

        var delta = monoNowMs - _networkMonoMs;
        if (delta < 0)
        {
            return null;
        }

        return _networkUtc.Value.AddMilliseconds(delta);
    }

    /// <summary>每次 tick 调用一次；发现异常时返回，由调用方记违约。</summary>
    public ClockAnomaly? Observe(DateTimeOffset wallNow, long monoNowMs)
    {
        if (!_initialized)
        {
            _initialized = true;
            _lastMonoMs = monoNowMs;
            _lastWall = wallNow;
            if (wallNow > HighWaterUtc)
            {
                HighWaterUtc = wallNow;
            }

            return null;
        }

        var monoDelta = monoNowMs - _lastMonoMs;
        var wallDelta = wallNow - _lastWall;
        var previousHighWater = HighWaterUtc;

        _lastMonoMs = monoNowMs;
        _lastWall = wallNow;
        if (wallNow > HighWaterUtc)
        {
            HighWaterUtc = wallNow;
        }

        if (monoDelta < 0)
        {
            // 单调计时归零：多半是机器重启。不是篡改，倒计时交给持久化值。
            return new ClockAnomaly(ClockAnomalyKind.MonotonicReset, TimeSpan.Zero, "单调计时器重置");
        }

        if (wallDelta < -RollbackTolerance)
        {
            return new ClockAnomaly(ClockAnomalyKind.RolledBack, wallDelta, $"墙钟向后跳了 {wallDelta.TotalMinutes:0.#} 分钟");
        }

        if (wallNow < previousHighWater - RollbackTolerance)
        {
            return new ClockAnomaly(
                ClockAnomalyKind.RolledBack,
                wallNow - previousHighWater,
                $"墙钟早于记录过的最大时间 {(previousHighWater - wallNow).TotalMinutes:0.#} 分钟");
        }

        var networkNow = EstimateNetworkNow(monoNowMs);
        if (networkNow is { } net)
        {
            var offset = wallNow - net;
            if (offset < -RollbackTolerance)
            {
                return new ClockAnomaly(ClockAnomalyKind.RolledBack, offset, $"墙钟比网络校时慢 {(-offset).TotalMinutes:0.#} 分钟");
            }

            if (offset > ForwardTolerance)
            {
                return new ClockAnomaly(ClockAnomalyKind.JumpedForward, offset, $"墙钟比网络校时快 {offset.TotalMinutes:0.#} 分钟");
            }
        }

        return null;
    }

    /// <summary>
    /// 用于日历型判断（总到期日、展示时间）的"现在"。
    /// 有网络校时时以网络为准，避免用户把日期改到考试之后。
    /// </summary>
    public DateTimeOffset SafeNow(DateTimeOffset wallNow, long monoNowMs)
    {
        var networkNow = EstimateNetworkNow(monoNowMs);
        if (networkNow is { } net && (net - wallNow).Duration() > TimeSpan.FromMinutes(1))
        {
            return net;
        }

        return wallNow;
    }
}