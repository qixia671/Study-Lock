using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StudyLock.Core.Protocol;

namespace StudyLock.App.ViewModels;

/// <summary>
/// 锁定屏（设计稿第 4 页）：黑底、只说三件事（背诵差多少、测试过没过、怎么出去）。
/// </summary>
public sealed partial class LockViewModel : ObservableObject, IInteractivePage
{
    private readonly MainViewModel _host;
    private readonly DispatcherTimer _countdown;
    private int _remainingSeconds;

    public LockViewModel(MainViewModel host, SessionViewDto view)
    {
        _host = host;
        _countdown = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _countdown.Tick += (_, _) => TickCountdown();
        MemorizeCommand = new AsyncRelayCommand(host.EnterMemorizeAsync);
        TestCommand = new AsyncRelayCommand(host.EnterTestAsync);
        AbandonCommand = new AsyncRelayCommand(host.ShowAbandonDialogAsync);
        UnlockCodeCommand = new AsyncRelayCommand(host.ShowUnlockCodeDialogAsync);
        LockedTag = view.Session.IsExtraStudy ? "加练新词 · 已锁定" : "每日学习 · 已锁定";
        MemorizeLine = "背诵：新词还差 30 个";
        TestLine = "测试：还没开始";
        MemorizeButtonText = "开始背诵";
        TestButtonText = "重新测试";
        TestHint = string.Empty;
        NoticeText = string.Empty;
        FooterText = string.Empty;
        RemainingText = string.Empty;
        Apply(view);
        _countdown.Start();
    }

    /// <summary>离开锁定屏时停表（例如解开锁之后）。</summary>
    public void Deactivate()
    {
        _countdown.Stop();
    }

    private void TickCountdown()
    {
        if (_remainingSeconds <= 0)
        {
            RemainingText = string.Empty;
            return;
        }

        _remainingSeconds--;
        RemainingText = _remainingSeconds > 0
            ? $"本次会话剩余 {ProgressFormatter.Clock(_remainingSeconds)}"
            : string.Empty;
    }

    public string LockedTag { get; }

    public string Headline { get; } = "今日任务还没完成";

    [ObservableProperty]
    public partial string MemorizeLine { get; private set; }

    [ObservableProperty]
    public partial string TestLine { get; private set; }

    [ObservableProperty]
    public partial string MemorizeButtonText { get; private set; }

    [ObservableProperty]
    public partial string TestButtonText { get; private set; }

    [ObservableProperty]
    public partial string FooterText { get; private set; }

    [ObservableProperty]
    public partial string RemainingText { get; private set; }

    [ObservableProperty]
    public partial bool CanTest { get; private set; }

    /// <summary>测试按钮为什么点不了 —— 锁屏里必须写清楚下一步，否则人会以为被锁死了。</summary>
    [ObservableProperty]
    public partial string TestHint { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    public partial string NoticeText { get; private set; }

    public bool HasNotice => !string.IsNullOrEmpty(NoticeText);

    public void Notice(string? message) => NoticeText = message ?? string.Empty;

    public IAsyncRelayCommand MemorizeCommand { get; }

    public IAsyncRelayCommand TestCommand { get; }

    public IAsyncRelayCommand AbandonCommand { get; }

    public IAsyncRelayCommand UnlockCodeCommand { get; }

    public void Apply(SessionViewDto view)
    {
        var target = Math.Max(1, view.Session.WordCounts?.Total ?? view.Session.Target.TargetWords);
        var introduced = Math.Max(0, view.Test.Introduced);
        var missing = Math.Max(0, target - view.Test.Reviewed);
        MemorizeLine = missing > 0
            ? $"学习与复习：还差 {missing} 个词"
            : "背诵：单词都过完了";
        MemorizeButtonText = introduced > 0 ? "继续背诵" : "开始背诵";

        var test = view.Test;
        CanTest = test.Available;

        // 已作答的卡片数（展示出来但还没答的那张不算）
        var reviewed = view.Test.Reviewed;
        var wrongToReview = Math.Max(0, test?.WrongToReview ?? 0);

        if (view.Session.Target.Target == StudyLock.Core.Models.ContractTarget.StudyMinutes)
        {
            TestLine = "本次按有效学习时长完成";
            TestButtonText = "无需测试";
            TestHint = $"还差 {ProgressFormatter.Duration(test?.StudySecondsRemaining ?? 0)} 有效时长。";
        }
        else if (test?.Passed == true)
        {
            TestLine = "测试：已通过";
            TestButtonText = "已通过";
            TestHint = test.StudySecondsRemaining > 0
                ? $"继续学习，还差 {ProgressFormatter.Duration(test.StudySecondsRemaining)} 有效时长。"
                : "严格测试已经通过。";
        }
        else if (wrongToReview > 0)
        {
            TestLine = $"测试：上次 {test!.Correct} / {test.Total}，未通过（需要 {test.PassLine} / {test.Total}）";
            TestButtonText = "重新测试";
            TestHint = $"先复习上次答错的 {wrongToReview} 个词，才能重新测试；点「{(introduced > 0 ? "继续背诵" : "开始背诵")}」就能复习。";
        }
        else if (CanTest)
        {
            TestLine = test!.Attempted
                ? $"测试：上次 {test.Correct} / {test.Total}，未通过（需要 {test.PassLine} / {test.Total}）"
                : $"测试：还没开始（通过线 {test.PassLine} / {test.Total}）";
            TestButtonText = test.Attempted ? "重新测试" : "开始测试";
            TestHint = $"可以开始严格测试：答对 {test.PassLine} / {test.Total} 才算通过。";
        }
        else
        {
            TestLine = $"测试：还没开始（通过线 {test?.PassLine ?? 0} / {test?.Total ?? target}）";
            TestButtonText = "开始测试";
            TestHint = $"背完 {target} 个词后开放（还差 {Math.Max(0, target - reviewed)} 个）。";
        }

        FooterText = view.Session.IsExtraStudy
            ? $"累计违约 {view.Session.ViolationCount} 次 · 本轮加练通过测试后解锁"
            : $"累计违约 {view.Session.ViolationCount} 次 · 完成今日学习目标后解锁";
        _remainingSeconds = (int)Math.Max(0, view.Session.RemainingMs / 1000);
        RemainingText = _remainingSeconds > 0 ? $"本次会话剩余 {ProgressFormatter.Clock(_remainingSeconds)}" : string.Empty;
    }

}