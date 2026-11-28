using System.Globalization;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StudyLock.Core.Models;
using StudyLock.Core.Protocol;

namespace StudyLock.App.ViewModels;

/// <summary>
/// 「今日」页：今日任务、三步流程（背诵 → 严格测试 → 完成）、强制模式与任务包侧栏。
/// </summary>
public sealed partial class TodayViewModel : ObservableObject
{
    private readonly MainViewModel _host;

    public TodayViewModel(MainViewModel host, BootstrapDto bootstrap)
    {
        _host = host;
        Bootstrap = bootstrap;
        RefreshCommand = new AsyncRelayCommand(host.ShowTodayAsync);
        MemorizeCommand = new AsyncRelayCommand(StartOrSetUpAsync, () =>
            (!_host.TodayCompleted && Bootstrap.WordCounts?.Total != 0) || Bootstrap.CanReviewToday || Bootstrap.HasActiveSession);
        StartExtraCommand = new AsyncRelayCommand(StartExtraAsync, () => ExtraWordCount() > 0);
        ExtraWordsText = Math.Min(10, Bootstrap.ExtraWordLimit).ToString(CultureInfo.InvariantCulture);
        TestCommand = new AsyncRelayCommand(host.EnterTestAsync);
        ImportTaskCommand = new AsyncRelayCommand(host.ShowForcedModeAsync);
        DateText = $"今日任务 · {DateTime.Now.ToString("M 月 d 日", CultureInfo.InvariantCulture)}";
        Headline = string.Empty;
        Subline = string.Empty;
        Step1Count = string.Empty;
        Step1ButtonText = string.Empty;
        Step1Hint = string.Empty;
        Step2Detail = string.Empty;
        Step2ButtonText = "开始测试";
        Step3Detail = "测试通过后，今天不再锁定";
        Step3Done = false;
        ForcedTitle = "强制模式：未开启";
        ForcedLine1 = "开启后，每日任务没完成就全屏锁定";
        ForcedLine2 = "监督人：—";
        ViolationLine = "累计违约：0 次";
        TaskLine = "还没有导入别人的任务包";
        TaskVerified = string.Empty;
        HasTask = false;
        Apply(null);
    }

    public BootstrapDto Bootstrap { get; }

    public bool ShowExtraStudy => Bootstrap.TodayCompleted && !Bootstrap.HasActiveSession;

    public bool CanChooseExtraWords => Bootstrap.ExtraWordLimit > 0;

    public bool WillLockOnStart => CanChooseExtraWords && RoundStartsLocked;

    private bool RoundStartsLocked => !Bootstrap.InMaintenance && (Bootstrap.ForcedModeEnabled || Bootstrap.Armed);

    public string ExtraStudyHint => CanChooseExtraWords
        ? $"词库 · {Bootstrap.ExtraDeckName}    可选 1–{Bootstrap.ExtraWordLimit} 词"
        : Bootstrap.ExtraStudyUnavailableReason ?? "暂时无法开始加练，请刷新后重试。";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartExtraCommand))]
    public partial string ExtraWordsText { get; set; }

    public IAsyncRelayCommand StartExtraCommand { get; }


    [ObservableProperty]
    public partial string DateText { get; private set; }

    [ObservableProperty]
    public partial string Headline { get; private set; }

    [ObservableProperty]
    public partial string Subline { get; private set; }

    [ObservableProperty]
    public partial string Step1Count { get; private set; }

    [ObservableProperty]
    public partial string Step1ButtonText { get; private set; }

    [ObservableProperty]
    public partial double Step1Percent { get; private set; }

    /// <summary>没武装时给一句明确的引导：开始学习前要先把每天的锁定打开。</summary>
    [ObservableProperty]
    public partial string Step1Hint { get; private set; }

    [ObservableProperty]
    public partial string Step2Detail { get; private set; }

    [ObservableProperty]
    public partial string Step2ButtonText { get; private set; }

    [ObservableProperty]
    public partial bool Step2Enabled { get; private set; }

    [ObservableProperty]
    public partial string Step3Detail { get; private set; }

    [ObservableProperty]
    public partial bool Step3Done { get; private set; }

    [ObservableProperty]
    public partial string ForcedTitle { get; private set; }

    [ObservableProperty]
    public partial string ForcedLine1 { get; private set; }

    [ObservableProperty]
    public partial string ForcedLine2 { get; private set; }

    [ObservableProperty]
    public partial string ViolationLine { get; private set; }

    [ObservableProperty]
    public partial string TaskLine { get; private set; }

    [ObservableProperty]
    public partial string TaskVerified { get; private set; }

    [ObservableProperty]
    public partial bool HasTask { get; private set; }

    public IAsyncRelayCommand RefreshCommand { get; }

    public IAsyncRelayCommand MemorizeCommand { get; }

    public IAsyncRelayCommand TestCommand { get; }

    public IAsyncRelayCommand ImportTaskCommand { get; }

    public async Task LoadAsync(SessionViewDto? view)
    {
        try
        {
            Apply(view);
            var stats = await _host.Connection.StatsAsync().ConfigureAwait(true);
            ViolationLine = $"累计违约：{stats.Violations} 次";

            // 不管用的是后台服务还是内嵌引擎，都读真实的强制模式状态。
            // 之前这里用 ServiceAvailable 当门禁，内嵌引擎下永远显示"未开启"，
            // 跟「强制模式」页显示的"已开启"自相矛盾。
            ForcedModeStatusDto? forced;
            try
            {
                forced = await _host.Connection.ForcedStatusAsync().ConfigureAwait(true);
            }
            catch (Exception)
            {
                forced = null;
            }

            if (forced is null)
            {
                ForcedTitle = "强制模式：状态读取失败";
                ForcedLine1 = "点右上角「强制模式」查看详情";
                ForcedLine2 = "监督人：—";
            }
            else
            {
                ForcedTitle = forced.ModeEnabled || forced.Armed ? "强制模式已开启" : "强制模式已关闭";
                ForcedLine1 = forced.InMaintenance ? "维护期间可自由学习。"
                    : forced.ModeEnabled || forced.Armed ? "开始学习或加练时会锁定。"
                    : "可以自由学习，也可登记监督人开启强制模式。";
                ForcedLine2 = forced.HasSupervisor
                    ? $"监督人 · {SupervisorName(forced)}"
                    : "还没有登记监督人";

                if (forced.Tasks.Count > 0)
                {
                    var task = forced.Tasks[0];
                    TaskLine = $"{task.IssuerName} · {task.GoalDescription} · 至 {task.ValidTo.ToLocalTime():M 月 d 日}";
                    TaskVerified = "签名已验证";
                    HasTask = true;
                }

            }

            Apply(view);
        }
        catch (Exception ex)
        {
            _host.ReportUnexpected(ex);
        }
    }

    private static string SupervisorName(ForcedModeStatusDto status)
    {
        var supervisor = status.Keys.FirstOrDefault(k =>
            string.Equals(k.RoleText, "监督人", StringComparison.Ordinal));
        return supervisor is null ? "已登记" : supervisor.DisplayName;
    }

    public void Apply(SessionViewDto? view)
    {
        var target = view?.Session.Target ?? Bootstrap.PlannedContract;
        var counts = view?.Session.WordCounts ?? Bootstrap.WordCounts;
        var total = counts?.Total ?? target?.TargetWords ?? _host.DailyWords;
        var reviewingAgain = view?.Session.IsDailyReview == true;
        var extra = view?.Session.IsExtraStudy == true;
        var studied = view?.Progress.StudiedSeconds ?? 0;
        var studyRemaining = target?.RemainingStudySeconds(studied) ?? 0;
        var isTimedOnly = target?.Target == ContractTarget.StudyMinutes;
        var test = view?.Test;
        var passLine = test?.PassLine ?? target?.RequiredCorrectAnswers(total) ?? (int)Math.Ceiling(total * 0.9);

        Step3Done = !reviewingAgain && !extra && (_host.TodayCompleted || view?.Session.Status == SessionStatus.Completed);
        Step3Detail = Step3Done ? "今日任务已完成" : extra ? "通过测试后解除本轮锁定" : reviewingAgain
            ? "完成这轮复习" : "全部目标达成后，今日任务解锁";
        Headline = Step3Done ? "今天的任务完成了" : extra ? $"加练 {total} 个新词" : reviewingAgain
            ? $"再次复习今天的 {total} 个词" : isTimedOnly
                ? $"有效学习 {target!.EffectiveStudyMinutes} 分钟"
                : counts?.Total == 0 ? "今天没有新词或到期复习词"
                    : counts is not null
                        ? $"学习 {counts.NewWords} 个新词 · 复习 {counts.ReviewWords} 个旧词"
                        : $"背 {total} 词，测试答对 {passLine} / {total}";
        var deckName = view?.Session.DeckName ?? Bootstrap.PlannedDeckName;
        var deckText = string.IsNullOrWhiteSpace(deckName) ? string.Empty : $"学习词库 · {deckName}";
        Subline = Step3Done ? string.Empty : Bootstrap.PlannedContractError ?? (studyRemaining > 0
            ? $"{deckText}{(deckText.Length > 0 ? " · " : string.Empty)}还需有效学习 {ProgressFormatter.Duration(studyRemaining)}"
            : deckText);

        var reviewed = test?.Reviewed ?? 0;
        Step1Count = Step3Done ? "已完成" : isTimedOnly
            ? $"{ProgressFormatter.Duration((int)studied)} / {target!.EffectiveStudyMinutes} 分钟"
            : $"{Math.Min(reviewed, total)} / {total}";
        Step1Percent = Step3Done ? 100 : isTimedOnly
            ? Math.Clamp(studied * 100d / (target!.EffectiveStudyMinutes * 60), 0, 100)
            : Math.Clamp(reviewed * 100d / Math.Max(1, total), 0, 100);
        Step1ButtonText = Step3Done ? (Bootstrap.CanReviewToday ? "再次复习" : "今日已完成") : reviewingAgain
            ? "继续复习" : counts?.Total == 0 ? "暂无任务" : view is not null ? "继续背诵"
                : "开始学习";
        Step1Hint = Step3Done && Bootstrap.CanReviewToday ? "可以再学一遍今天的单词。"
            : view is null && !Step3Done && counts?.Total != 0 && RoundStartsLocked
                ? "开始学习后会立即进入全屏锁定。"
                : string.Empty;

        if (Step3Done || isTimedOnly || test is null)
        {
            Step2Detail = Step3Done ? "今日目标已达成" : isTimedOnly ? "按有效时长完成" : "背完单词后开放";
            Step2Enabled = false;
            Step2ButtonText = Step3Done ? "已完成" : isTimedOnly ? "无需测试" : "开始测试";
            return;
        }

        if (test.Passed)
        {
            Step2Detail = $"已通过（{test.Correct} / {test.Total}）";
            Step2Enabled = false;
            Step2ButtonText = "已通过";
        }
        else if (test.Available)
        {
            Step2Detail = test.Attempted
                ? $"上次 {test.Correct} / {test.Total}，未通过（需要 {test.PassLine} / {test.Total}）"
                : $"一次通过线 {passLine} / {test.Total}";
            Step2Enabled = true;
            Step2ButtonText = test.Attempted ? "重新测试" : "开始测试";
        }
        else
        {
            Step2Detail = string.IsNullOrWhiteSpace(test.Reason)
                ? $"背完 {total} 词后开放"
                : test.Reason;
            Step2Enabled = false;
            Step2ButtonText = "未开放";
        }
    }

    private Task StartOrSetUpAsync()
        => _host.TodayCompleted && Bootstrap.CanReviewToday && !Bootstrap.HasActiveSession
            ? _host.EnterMemorizeAsync(repeatDailyTask: true)
            : _host.EnterMemorizeAsync();

    private int ExtraWordCount()
        => int.TryParse(ExtraWordsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
            && count >= 1 && count <= Bootstrap.ExtraWordLimit ? count : 0;

    private async Task StartExtraAsync()
    {
        var count = ExtraWordCount();
        if (count == 0)
        {
            return;
        }

        var lockHint = WillLockOnStart ? "开始后会立即锁定，通过严格测试后解锁。" : "学完后需通过严格测试。";
        var confirm = MessageBox.Show(Application.Current.MainWindow,
            $"在「{Bootstrap.ExtraDeckName}」加练 {count} 个新词？{lockHint}",
            "确认开始加练", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (confirm == MessageBoxResult.Yes)
        {
            await _host.EnterMemorizeAsync(repeatDailyTask: false, extraNewWords: count).ConfigureAwait(true);
        }
    }
}