using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StudyLock.Core.Protocol;

namespace StudyLock.App.ViewModels;

/// <summary>进度页：把统计数字按设计稿的卡片排出来。</summary>
public sealed partial class StatsViewModel : ObservableObject
{
    private readonly MainViewModel _host;

    public StatsViewModel(MainViewModel host)
    {
        _host = host;
        AccuracyText = "—";
        DeckName = "—";
        TotalWordsText = "—";
        MasteredText = "—";
        StreakText = "—";
        Summary = "还在读取守卫服务的统计…";
        RetestText = "—";
        ErrorMessage = string.Empty;

        RefreshCommand = new AsyncRelayCommand(LoadAsync);
        HomeCommand = new AsyncRelayCommand(host.ShowTodayAsync);
    }

    [ObservableProperty]
    public partial string AccuracyText { get; private set; }

    [ObservableProperty]
    public partial string DeckName { get; private set; }

    [ObservableProperty]
    public partial string TotalWordsText { get; private set; }

    [ObservableProperty]
    public partial string MasteredText { get; private set; }

    [ObservableProperty]
    public partial string StreakText { get; private set; }

    [ObservableProperty]
    public partial string Summary { get; private set; }

    [ObservableProperty]
    public partial string RetestText { get; private set; }

    public ObservableCollection<ReviewWordRow> FrequentlyMissed { get; } = [];

    public ObservableCollection<DayRow> Days { get; } = [];

    public ObservableCollection<ViolationRow> Violations { get; } = [];

    [ObservableProperty]
    public partial string ErrorMessage { get; private set; }

    public IAsyncRelayCommand RefreshCommand { get; }

    public IAsyncRelayCommand HomeCommand { get; }

    public async Task LoadAsync()
    {
        try
        {
            var stats = await _host.Connection.StatsAsync().ConfigureAwait(true);
            DeckName = stats.DeckName;
            AccuracyText = stats.Answered == 0 ? "—" : $"{stats.AverageAccuracy * 100:0.#}%";
            TotalWordsText = $"{stats.TotalWords:N0}";
            MasteredText = $"{stats.MasteredWords:N0}";
            StreakText = $"{stats.CurrentStreakDays} 天";
            Summary = $"共 {stats.TotalSessions} 次会话（完成 {stats.CompletedSessions}、放弃 {stats.AbandonedSessions}）· 违约 {stats.Violations} 次";

            RetestText = stats.RetestAnswered == 0 ? "近 7 天还没有复测记录"
                : $"{stats.RetestCorrect * 100d / stats.RetestAnswered:0.#}% · 答对 {stats.RetestCorrect} / {stats.RetestAnswered} 题";
            FrequentlyMissed.Clear();
            foreach (var item in stats.FrequentlyMissed)
            {
                FrequentlyMissed.Add(new ReviewWordRow(item.Word, $"{item.DeckName} · 错 {item.Misses} 次"));
            }

            Days.Clear();
            foreach (var day in stats.Last7Days)
            {
                Days.Add(new DayRow
                {
                    DateText = DateTime.TryParse(day.Date, out var date)
                        ? date.ToString("M/d")
                        : day.Date,
                    StudiedText = ProgressFormatter.Duration((int)day.StudiedSeconds),
                    WordCountText = $"{day.StudiedWords:N0} 词",
                });
            }

            Violations.Clear();
            foreach (var violation in stats.RecentViolations.Take(8))
            {
                Violations.Add(new ViolationRow
                {
                    WhenText = violation.AtUtc.ToLocalTime().ToString("M/d HH:mm"),
                    Description = violation.Description,
                });
            }

            ErrorMessage = string.Empty;
        }
        catch (Exception ex)
        {
            ErrorMessage = MainViewModel.Describe(ex);
        }
    }
}

public sealed record ReviewWordRow(string Word, string Detail);

public sealed class DayRow
{
    public string DateText { get; init; } = string.Empty;

    public string StudiedText { get; init; } = string.Empty;

    public string WordCountText { get; init; } = string.Empty;
}

public sealed class ViolationRow
{
    public string WhenText { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;
}