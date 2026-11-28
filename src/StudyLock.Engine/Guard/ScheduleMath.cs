using StudyLock.Core.Config;
using StudyLock.Core.Protocol;

namespace StudyLock.Engine.Guard;

/// <summary>
/// 学习时间窗计算。全部按本地时区解释（学生看到的时间就是墙上时间），
/// 支持跨午夜的时间段（例如 23:00–01:00）。
/// </summary>
public static class ScheduleMath
{
    /// <summary>当前是否处于锁定时间窗。未启用时间段时视为"一直锁"。</summary>
    public static bool InWindow(GuardOptions options, DateTimeOffset utc)
    {
        var sched = options.Schedule;
        if (!sched.Enabled)
        {
            return true;
        }

        if (!sched.TryParseWindow(out var start, out var end))
        {
            return true;
        }

        var local = utc.ToLocalTime();
        var iso = IsoDay(local.DayOfWeek);
        var time = TimeOnly.FromDateTime(local.DateTime);

        if (start <= end)
        {
            return sched.Days.Contains(iso) && time >= start && time < end;
        }

        if (time >= start)
        {
            return sched.Days.Contains(iso);
        }

        if (time < end)
        {
            var previous = iso == 1 ? 7 : iso - 1;
            return sched.Days.Contains(previous);
        }

        return false;
    }

    /// <summary>下一个时间窗的开始时间（UTC）。找不到返回 null。</summary>
    public static DateTimeOffset? NextWindowStart(GuardOptions options, DateTimeOffset utc)
    {
        var sched = options.Schedule;
        if (!sched.Enabled || !sched.TryParseWindow(out var start, out _))
        {
            return null;
        }

        var local = utc.ToLocalTime();
        for (var offset = 0; offset <= 14; offset++)
        {
            var date = local.Date.AddDays(offset);
            var iso = IsoDay(date.DayOfWeek);
            if (!sched.Days.Contains(iso))
            {
                continue;
            }

            var candidateLocal = date + start.ToTimeSpan();
            var candidate = new DateTimeOffset(candidateLocal, TimeZoneInfo.Local.GetUtcOffset(candidateLocal));
            if (candidate > utc)
            {
                return candidate.ToUniversalTime();
            }
        }

        return null;
    }

    public static ScheduleDto ToDto(GuardOptions options, DateTimeOffset utc)
    {
        var sched = options.Schedule;
        var next = NextWindowStart(options, utc);
        return new ScheduleDto
        {
            Enabled = sched.Enabled,
            StartTime = sched.StartTime,
            EndTime = sched.EndTime,
            Days = sched.Days.OrderBy(d => d).ToList(),
            InWindow = InWindow(options, utc),
            NextWindowUtc = next,
            MinutesUntilNextWindow = next is null
                ? 0
                : (long)Math.Max(0, Math.Round((next.Value - utc).TotalMinutes)),
        };
    }

    /// <summary>本地日期字符串，用于"今天是否已经锁过"这类按日判断。</summary>
    public static string DayKey(DateTimeOffset utc) => utc.ToLocalTime().ToString("yyyy-MM-dd");

    private static int IsoDay(DayOfWeek day) => day == DayOfWeek.Sunday ? 7 : (int)day;
}