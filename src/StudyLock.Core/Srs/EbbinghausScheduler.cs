using StudyLock.Core.Models;

namespace StudyLock.Core.Srs;

/// <summary>按日安排复习，间隔逐步拉长。同一天的多次作答只更新一次排期。</summary>
public static class EbbinghausScheduler
{
    private static readonly int[] Intervals = [1, 2, 4, 7, 15, 30];

    public const int MasteryStage = 7;

    public static bool IsMastered(SrsState state) => state.ReviewStage >= MasteryStage;

    public static bool IsDueToday(SrsState state, DateTimeOffset now)
    {
        var today = now.ToLocalTime().Date;
        return state.LastReviewedUtc?.ToLocalTime().Date != today
            && (state.DueUtc is null || state.DueUtc.Value.ToLocalTime().Date <= today);
    }

    public static SrsState Review(SrsState state, int quality, DateTimeOffset now)
    {
        if (!IsDueToday(state, now))
        {
            return state;
        }

        var next = state.Clone();
        next.TotalReviews++;
        next.LastReviewedUtc = now;
        if (quality >= 3)
        {
            var stage = next.ReviewStage ?? PreviousStage(next);
            next.Repetitions = Math.Clamp(stage, 0, Intervals.Length) + 1;
            next.IntervalDays = Intervals[Math.Min(next.Repetitions - 1, Intervals.Length - 1)];
        }
        else
        {
            next.Lapses++;
            next.Repetitions = 0;
            next.IntervalDays = Intervals[0];
        }

        next.ReviewStage = next.Repetitions;
        var dueDate = now.ToLocalTime().Date.AddDays(next.IntervalDays);
        next.DueUtc = new DateTimeOffset(dueDate, TimeZoneInfo.Local.GetUtcOffset(dueDate)).ToUniversalTime();
        return next;
    }

    private static int PreviousStage(SrsState state)
    {
        var stage = Math.Clamp(state.Repetitions, 0, Intervals.Length);
        return stage > 0 && state.IntervalDays == Intervals[stage - 1] ? stage : 0;
    }
}
