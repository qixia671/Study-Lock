using StudyLock.Core.Models;

namespace StudyLock.Core.Srs;

/// <summary>
/// 简化版 SM-2 间隔重复。答对（质量 ≥ 3）按 1 天 → 6 天 → 上次间隔 × 难度系数 递进；
/// 答错（质量 &lt; 3）重置进度并在次日重新进入复习队列。
/// </summary>
public static class Sm2Scheduler
{
    public const double MinimumEasiness = 1.3;

    public const double DefaultEasiness = 2.5;

    /// <summary>长期掌握所需的连续答对次数（统计口径，与契约内的"当场掌握"分开）。</summary>
    public const int LongTermMasteryRepetitions = 3;

    /// <summary>一次复习后返回新的状态，入参不会被修改。</summary>
    public static SrsState Review(SrsState state, int quality, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(state);
        var q = Math.Clamp(quality, 0, 5);
        var next = state.Clone();
        next.TotalReviews++;
        next.LastReviewedUtc = now;

        if (q >= 3)
        {
            next.Repetitions++;
            next.IntervalDays = next.Repetitions switch
            {
                1 => 1,
                2 => 6,
                _ => Math.Max(1, (int)Math.Round(next.IntervalDays * next.EasinessFactor, MidpointRounding.AwayFromZero)),
            };
            next.DueUtc = now.AddDays(next.IntervalDays);
        }
        else
        {
            next.Lapses++;
            next.Repetitions = 0;
            next.IntervalDays = 1;
            next.DueUtc = now.AddDays(1);
        }

        var updated = next.EasinessFactor + (0.1 - (5 - q) * (0.08 + (5 - q) * 0.02));
        next.EasinessFactor = Math.Max(MinimumEasiness, Math.Round(updated, 4));
        return next;
    }

    /// <summary>长期掌握判定：连续答对次数达到阈值。</summary>
    public static bool IsLongTermMastered(SrsState state, int requiredRepetitions = LongTermMasteryRepetitions)
        => state.Repetitions >= Math.Max(1, requiredRepetitions);

    /// <summary>是否到期待复习。</summary>
    public static bool IsDue(SrsState state, DateTimeOffset now)
        => state.DueUtc is null || state.DueUtc <= now;

    /// <summary>给定答对质量，返回给界面的提示文案。</summary>
    public static string DescribeQuality(int quality) => quality switch
    {
        <= 2 => "忘记",
        3 => "模糊",
        4 => "记得",
        _ => "熟练",
    };
}