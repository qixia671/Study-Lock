using StudyLock.Core.Config;
using StudyLock.Engine.Guard;

namespace StudyLock.Tests;

public class ScheduleMathTests
{
    private static GuardOptions Options(string start = "20:00", string end = "22:00", params int[] days) => new()
    {
        Schedule = new ScheduleOptions
        {
            Enabled = true,
            StartTime = start,
            EndTime = end,
            Days = days.Length == 0 ? new List<int> { 1, 2, 3, 4, 5, 6, 7 } : days.ToList(),
        },
    };

    private static DateTimeOffset Local(int year, int month, int day, int hour, int minute) =>
        new(new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Local));

    [Fact]
    public void DisabledScheduleMeansAlwaysInWindow()
    {
        var options = Options();
        options.Schedule.Enabled = false;

        Assert.True(ScheduleMath.InWindow(options, Local(2026, 5, 4, 3, 0)));
    }

    [Fact]
    public void InsideWindowIsDetected()
    {
        var options = Options();

        Assert.True(ScheduleMath.InWindow(options, Local(2026, 5, 4, 20, 30)));
        Assert.True(ScheduleMath.InWindow(options, Local(2026, 5, 4, 21, 59)));
        Assert.False(ScheduleMath.InWindow(options, Local(2026, 5, 4, 19, 59)));
        Assert.False(ScheduleMath.InWindow(options, Local(2026, 5, 4, 22, 0)));
    }

    [Fact]
    public void CrossMidnightWindowWorks()
    {
        var options = Options("22:00", "02:00");

        Assert.True(ScheduleMath.InWindow(options, Local(2026, 5, 4, 23, 30)));
        Assert.True(ScheduleMath.InWindow(options, Local(2026, 5, 5, 1, 0)));
        Assert.False(ScheduleMath.InWindow(options, Local(2026, 5, 5, 3, 0)));
        Assert.False(ScheduleMath.InWindow(options, Local(2026, 5, 4, 21, 0)));
    }

    [Fact]
    public void DayFilterUsesIsoWeekdays()
    {
        // 2026-05-08 是星期五。
        var options = Options("20:00", "22:00", 5);

        Assert.True(ScheduleMath.InWindow(options, Local(2026, 5, 8, 20, 30)));
        Assert.False(ScheduleMath.InWindow(options, Local(2026, 5, 9, 20, 30)));
    }

    [Fact]
    public void NextWindowStartLooksForward()
    {
        var options = Options();

        var next = ScheduleMath.NextWindowStart(options, Local(2026, 5, 4, 12, 0));

        Assert.NotNull(next);
        Assert.Equal(Local(2026, 5, 4, 20, 0), next!.Value.ToLocalTime().DateTime);
    }

    [Fact]
    public void NextWindowStartWrapsToTomorrowAfterWindow()
    {
        var options = Options();

        var next = ScheduleMath.NextWindowStart(options, Local(2026, 5, 4, 23, 0));

        Assert.NotNull(next);
        Assert.Equal(Local(2026, 5, 5, 20, 0), next!.Value.ToLocalTime().DateTime);
    }

    [Fact]
    public void DtoReportsCountdown()
    {
        var options = Options();

        var dto = ScheduleMath.ToDto(options, Local(2026, 5, 4, 12, 0));

        Assert.True(dto.Enabled);
        Assert.False(dto.InWindow);
        Assert.NotNull(dto.NextWindowUtc);
        Assert.InRange(dto.MinutesUntilNextWindow, 479, 481);
    }

    [Fact]
    public void BadTimeStringsFallBackToAlwaysLocked()
    {
        // 配置写坏了宁可多锁，也不能因为解析失败就不锁。
        var options = Options("25:99", "22:00");

        Assert.True(ScheduleMath.InWindow(options, Local(2026, 5, 4, 3, 0)));
    }
}