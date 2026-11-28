using System.Diagnostics;
using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StudyLock.App.Services;
using StudyLock.Core.Models;
using StudyLock.Core.Protocol;

namespace StudyLock.App.ViewModels;

/// <summary>
/// 「背诵新词」页：一次一张卡，单词/音标/释义/例句直接展示，底部三档评级。
/// </summary>
public sealed partial class MemorizeViewModel : ObservableObject, IInteractivePage
{
    private readonly MainViewModel _host;
    private readonly Stopwatch _cardShown = Stopwatch.StartNew();
    private readonly DispatcherTimer _countdown;
    private int _remainingSeconds;
    private ContractSpec? _contract;
    private string? _cardId;

    public MemorizeViewModel(MainViewModel host, SessionViewDto view)
    {
        _host = host;
        _countdown = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _countdown.Tick += (_, _) => TickCountdown();
        SessionId = string.Empty;
        DeckName = string.Empty;
        ContractSummary = string.Empty;
        CounterText = "背诵新词 · 第 1 / 30 个";
        StatusText = "有效学习 0:00 · 无操作 30 秒自动暂停";
        Word = string.Empty;
        Phonetic = string.Empty;
        Meaning = string.Empty;
        ExampleEn = string.Empty;
        ExampleZh = string.Empty;
        CardReason = string.Empty;
        Feedback = string.Empty;
        RemainingText = "--:--";
        CooldownText = string.Empty;
        TestHint = string.Empty;
        NoticeText = string.Empty;

        AnswerCommand = new AsyncRelayCommand<string>(AnswerAsync, _ => !IsBusy);
        TestCommand = new AsyncRelayCommand(host.EnterTestAsync);
        AbandonCommand = new AsyncRelayCommand(host.ShowAbandonDialogAsync);
        UnlockCodeCommand = new AsyncRelayCommand(host.ShowUnlockCodeDialogAsync);
        PronounceCommand = new RelayCommand(Pronounce);
        Apply(view);
        _countdown.Start();
    }

    /// <summary>离开背诵页时停表，别让倒计时在后台继续跑。</summary>
    public void Deactivate()
    {
        _countdown.Stop();
    }

    private void TickCountdown()
    {
        if (_remainingSeconds <= 0)
        {
            RemainingText = "00:00";
            return;
        }

        _remainingSeconds--;
        RemainingText = ProgressFormatter.Clock(_remainingSeconds);
    }

    [ObservableProperty]
    public partial string SessionId { get; private set; }

    [ObservableProperty]
    public partial string DeckName { get; private set; }

    [ObservableProperty]
    public partial string ContractSummary { get; private set; }

    [ObservableProperty]
    public partial string CounterText { get; private set; }

    [ObservableProperty]
    public partial string StatusText { get; private set; }

    [ObservableProperty]
    public partial double Percent { get; private set; }

    [ObservableProperty]
    public partial string Word { get; private set; }

    [ObservableProperty]
    public partial string Phonetic { get; private set; }

    [ObservableProperty]
    public partial string Meaning { get; private set; }

    [ObservableProperty]
    public partial string ExampleEn { get; private set; }

    [ObservableProperty]
    public partial string ExampleZh { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCardReason))]
    public partial string CardReason { get; private set; }

    public bool HasCardReason => !string.IsNullOrWhiteSpace(CardReason);

    [ObservableProperty]
    public partial string Feedback { get; private set; }

    [ObservableProperty]
    public partial string RemainingText { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCooldown))]
    public partial string CooldownText { get; private set; }

    public bool HasCooldown => !string.IsNullOrWhiteSpace(CooldownText);

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AnswerCommand))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial bool CanTest { get; private set; }

    [ObservableProperty]
    public partial string TestHint { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    public partial string NoticeText { get; private set; }

    public bool HasNotice => !string.IsNullOrEmpty(NoticeText);

    public void Notice(string? message) => NoticeText = message ?? string.Empty;

    public IAsyncRelayCommand<string> AnswerCommand { get; }

    public IAsyncRelayCommand TestCommand { get; }

    public IAsyncRelayCommand AbandonCommand { get; }

    public IAsyncRelayCommand UnlockCodeCommand { get; }

    public IRelayCommand PronounceCommand { get; }

    public void Apply(SessionViewDto view)
    {
        SessionId = view.Session.Id;
        DeckName = view.Session.DeckName;
        ContractSummary = view.Session.ContractSummary;

        _contract = view.Session.Target;
        var target = Math.Max(1, view.Session.WordCounts?.Total ?? _contract.TargetWords);
        var activity = view.Session.IsExtraStudy ? "加练新词" : view.Session.IsDailyReview ? "再次复习" : "学习与复习";
        var introduced = Math.Max(0, view.Test?.Introduced ?? 0);
        // 当前这块卡本身已经算"引入"了，所以直接显示已引入的数量；
        // 以前用 introduced + 1，再加上服务端答完一题会同时引入下一题，看起来一次跳两个。
        var position = Math.Clamp(introduced, 1, target);
        var reviewed = view.Test?.Reviewed ?? 0;
        CounterText = reviewed >= target
            ? $"{activity} · 已学习 {target} / {target} 个"
            : $"{activity} · 第 {position} / {target} 个";
        Percent = Math.Clamp(position * 100d / target, 0, 100);

        ApplyStudyTime(view.Progress.StudiedSeconds);

        // 心跳每 2 秒才来一次，倒计时靠本地每秒一跳才顺眼；心跳到达时再校准。
        _remainingSeconds = (int)Math.Max(0, view.Session.RemainingMs / 1000);
        RemainingText = ProgressFormatter.Clock(_remainingSeconds);
        CooldownText = view.Session.CooldownRemainingMs > 0
            ? $"放弃冷静期剩余 {ProgressFormatter.Clock(view.Session.CooldownRemainingMs / 1000)}"
            : string.Empty;

        CanTest = view.Test?.Available == true;
        var wrongToReview = Math.Max(0, view.Test?.WrongToReview ?? 0);
        var left = Math.Max(0, target - reviewed);
        TestHint = view.Test?.Passed == true ? "严格测试已通过，继续学习以补足有效时长。"
            : _contract.Target == ContractTarget.StudyMinutes ? "本次按有效学习时长完成。"
            : CanTest ? $"可以开始严格测试，通过线 {view.Test!.PassLine} / {view.Test.Total}。"
            : wrongToReview > 0 ? $"先复习上次答错的 {wrongToReview} 个词，才能重新测试。"
            : $"背完 {target} 词后开放（还差 {left} 个）。";

        ApplyCard(view.Card);
    }

    public void ApplyHeartbeat(HeartbeatResult result)
    {
        _remainingSeconds = (int)Math.Max(0, result.RemainingMs / 1000);
        RemainingText = ProgressFormatter.Clock(_remainingSeconds);
        if (result.Progress is not null)
        {
            ApplyStudyTime(result.Progress.StudiedSeconds);
        }
    }

    private void ApplyStudyTime(long studiedSeconds)
    {
        var studied = ProgressFormatter.Duration((int)studiedSeconds);
        var remaining = _contract?.RemainingStudySeconds(studiedSeconds) ?? 0;
        var target = remaining > 0 ? $" · 还差 {ProgressFormatter.Duration(remaining)}" : string.Empty;
        var paused = IdleMonitor.GetIdleSeconds() >= 30 ? " · 已暂停计时（无操作）" : string.Empty;
        StatusText = $"有效学习 {studied}{target}{paused}";
    }

    private void ApplyCard(QaCard? card)
    {
        if (card is null)
        {
            _cardId = null;
            Word = "本轮单词都过完了";
            Phonetic = string.Empty;
            Meaning = "去「今日」页看看要不要开始严格测试。";
            ExampleEn = string.Empty;
            ExampleZh = string.Empty;
            CardReason = string.Empty;
            return;
        }

        _cardId = card.Id;
        Word = card.Word;
        Phonetic = card.Phonetic;
        Meaning = card.Meaning;
        ExampleEn = card.ExampleEn;
        ExampleZh = card.ExampleZh;
        CardReason = DescribeReason(card.Reason);
        _cardShown.Restart();
        OnPropertyChanged(nameof(HasCardReason));
    }

    /// <summary>把引擎给的英文 reason 变成给人看的话，直接显示英文太像调试信息。</summary>
    private static string DescribeReason(string? reason)
    {
        return reason switch
        {
            "current" => "这张卡还没作答",
            "retry" => "上次答错了，再复习一次",
            "due" => "到期复习",
            "new" => "新词",
            "strengthen" => "再巩固一次",
            "reinforce" => "复习",
            null or "" => string.Empty,
            _ => reason
        };
    }

    private async Task AnswerAsync(string? qualityText)
    {
        if (IsBusy || _cardId is null || !int.TryParse(qualityText, out var quality))
        {
            return;
        }

        IsBusy = true;
        AnswerCommand.NotifyCanExecuteChanged();
        try
        {
            var reaction = (int)Math.Clamp(_cardShown.ElapsedMilliseconds, 0, 600_000);
            var result = await _host.Connection.AnswerAsync(new AnswerRequest
            {
                SessionId = SessionId,
                CardId = _cardId,
                Quality = quality,
                ReactionMs = reaction,
                ClientMonotonicMs = Environment.TickCount64,
            }).ConfigureAwait(true);

            Feedback = result.Accepted
                ? result.Feedback ?? (result.Correct ? "记住了。" : "没关系，这张卡稍后会再出现。")
                : result.RejectedReason ?? "这次没有记入统计。";

            if (result.SessionCompleted)
            {
                _host.OnSessionCompleted();
                return;
            }

            if (result.Accepted && result.NextCard is not null)
            {
                ApplyCard(result.NextCard);
            }

            var view = await _host.ReloadViewAsync().ConfigureAwait(true);
            if (view is not null)
            {
                Apply(view);
            }
        }
        catch (Exception ex)
        {
            Feedback = MainViewModel.Describe(ex);
        }
        finally
        {
            IsBusy = false;
            AnswerCommand.NotifyCanExecuteChanged();
        }
    }

    public bool ShowPhonetic => _host.Preferences.ShowPhonetic;

    public bool ShowExamples => _host.Preferences.ShowExamples;

    private void Pronounce()
    {
        if (string.IsNullOrWhiteSpace(Word))
        {
            return;
        }

        try
        {
            var voice = Type.GetTypeFromProgID("SAPI.SpVoice");
            if (voice is null)
            {
                return;
            }

            dynamic speaker = Activator.CreateInstance(voice)!;
            speaker.Rate = _host.Preferences.SpeechRate;
            speaker.Speak(Word, 3);
        }
        catch (Exception)
        {
            Feedback = "这台机器没有可用的语音朗读组件。";
        }
    }
}

internal static class ProgressFormatter
{
    public static string Clock(long seconds)
    {
        seconds = Math.Max(0, seconds);
        return $"{seconds / 60:00}:{seconds % 60:00}";
    }

    public static string Duration(int seconds)
    {
        if (seconds < 60)
        {
            return $"{seconds} 秒";
        }

        var minutes = seconds / 60;
        if (minutes < 60)
        {
            return $"{minutes} 分 {seconds % 60} 秒";
        }

        return $"{minutes / 60} 小时 {minutes % 60} 分";
    }

    public static string Count(int value) => value.ToString("N0", CultureInfo.InvariantCulture);
}