using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StudyLock.Core.Protocol;

namespace StudyLock.App.ViewModels;

/// <summary>
/// 「严格测试」页：根据试卷显示词义题或拼写题，通过线由契约决定。
/// </summary>
public sealed partial class TestViewModel : ObservableObject, IInteractivePage
{
    private readonly MainViewModel _host;
    private readonly DispatcherTimer _timer;
    private int _secondsLeft;
    private string? _questionId;

    public TestViewModel(MainViewModel host, TestStateDto state)
    {
        _host = host;
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _timer.Tick += async (_, _) => await OnTickAsync().ConfigureAwait(true);

        SessionId = string.Empty;
        HeaderText = "严格测试";
        TimerText = "剩余 00:20";
        Prompt = "选出正确的释义";
        Word = string.Empty;
        Phonetic = string.Empty;
        IsMultipleChoice = true;
        Options = [];
        Spelling = string.Empty;
        CorrectText = "答对 0";
        WrongText = "答错 0";
        RemainingText = "还能错 0 题";
        PassLineText = "通过线 0 / 30";
        Feedback = string.Empty;
        ExpectedText = string.Empty;
        ResultTitle = string.Empty;
        ResultDetail = string.Empty;

        ChooseCommand = new AsyncRelayCommand<string>(ChooseAsync);
        SubmitSpellingCommand = new AsyncRelayCommand(SubmitSpellingAsync);
        BackCommand = new AsyncRelayCommand(host.ShowTodayAsync);
        ReviewCommand = new AsyncRelayCommand(host.EnterMemorizeAsync);
        RetryCommand = new AsyncRelayCommand(host.EnterTestAsync);

        Apply(state);
        _timer.Start();
    }

    /// <summary>
    /// 离开测试页时停表。否则计时器会在后台继续跑，
    /// 20 秒后把用户根本没在看的那道题判成超时答错。
    /// </summary>
    public void Deactivate()
    {
        _timer.Stop();
    }

    [ObservableProperty]
    public partial string SessionId { get; private set; }

    [ObservableProperty]
    public partial string HeaderText { get; private set; }

    [ObservableProperty]
    public partial string TimerText { get; private set; }

    [ObservableProperty]
    public partial double Percent { get; private set; }

    [ObservableProperty]
    public partial string Prompt { get; private set; }

    [ObservableProperty]
    public partial string Word { get; private set; }

    [ObservableProperty]
    public partial string? Phonetic { get; private set; }

    [ObservableProperty]
    public partial bool IsMultipleChoice { get; private set; }

    /// <summary>题干字号：选择题 54，拼写题 26（中文释义太长，放大会溢出）。</summary>
    [ObservableProperty]
    public partial double PromptFontSize { get; private set; } = 54;

    [ObservableProperty]
    public partial System.Windows.TextWrapping PromptWrap { get; private set; } = System.Windows.TextWrapping.NoWrap;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(QuestionInstructions))]
    public partial bool IsSpelling { get; private set; }

    public string QuestionInstructions => IsSpelling
        ? "看释义，输入英文单词。"
        : "看英文单词，选择释义。";

    [ObservableProperty]
    public partial List<string> Options { get; private set; }

    [ObservableProperty]
    public partial string Spelling { get; set; }

    [ObservableProperty]
    public partial string CorrectText { get; private set; }

    [ObservableProperty]
    public partial string WrongText { get; private set; }

    [ObservableProperty]
    public partial string RemainingText { get; private set; }

    [ObservableProperty]
    public partial string PassLineText { get; private set; }

    [ObservableProperty]
    public partial string Feedback { get; private set; }

    [ObservableProperty]
    public partial string ExpectedText { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsQuestionVisible))]
    public partial bool Finished { get; private set; }

    /// <summary>结果页只显示结果与按钮，题目区整块收起来。</summary>
    public bool IsQuestionVisible => !Finished;

    [ObservableProperty]
    public partial bool Passed { get; private set; }

    public string ReviewButtonText => Passed ? "继续学习" : "复习错词";

    partial void OnPassedChanged(bool value) => OnPropertyChanged(nameof(ReviewButtonText));

    [ObservableProperty]
    public partial string ResultTitle { get; private set; }

    [ObservableProperty]
    public partial string ResultDetail { get; private set; }

    [ObservableProperty]
    public partial bool IsBusy { get; private set; }

    public IAsyncRelayCommand<string> ChooseCommand { get; }

    public IAsyncRelayCommand SubmitSpellingCommand { get; }

    public IAsyncRelayCommand BackCommand { get; }

    public IAsyncRelayCommand ReviewCommand { get; }

    public IAsyncRelayCommand RetryCommand { get; }

    public void ApplyHeartbeat(HeartbeatResult result)
    {
        // 会话剩余时间在侧栏里不重复展示：这一页的主计时是单题 20 秒。
    }

    private void Apply(TestStateDto state)
    {
        SessionId = state.SessionId;
        HeaderText = state.Current is null
            ? $"严格测试 · 共 {state.Total} 题"
            : $"严格测试 · 第 {Math.Min(state.Answered + 1, state.Total)} / {state.Total} 题";
        Percent = state.Total <= 0 ? 0 : Math.Clamp(state.Answered * 100d / state.Total, 0, 100);
        CorrectText = $"答对 √{state.Correct}";
        WrongText = $"答错 ×{state.Wrong}";
        var left = Math.Max(0, state.MaxWrong - state.Wrong);
        RemainingText = $"还能错 {left} 题";
        PassLineText = $"通过线 {state.PassLine} / {state.Total}";

        if (state.Current is null)
        {
            Finished = true;
            Passed = state.Passed;
            ResultTitle = state.Passed ? "测试通过" : "这次没过";
            ResultDetail = state.Passed
                ? state.StudySecondsRemaining > 0
                    ? $"答对 {state.Correct} / {state.Total}，还需有效学习 {ProgressFormatter.Duration(state.StudySecondsRemaining)}。"
                    : $"答对 {state.Correct} / {state.Total}，今天的任务完成了。"
                : $"答对 {state.Correct} / {state.Total}，需要 {state.PassLine}。先复习答错的词，再来一次。";
            TimerText = string.Empty;
            _timer.Stop();
            // 答完之后题目本身要收起来，只留结果，否则旧选项和旧单词还挂在结果上面。
            Prompt = string.Empty;
            Word = string.Empty;
            Phonetic = string.Empty;
            IsMultipleChoice = false;
            IsSpelling = false;
            Options = [];
            RemainingText = string.Empty;
            OnPropertyChanged(nameof(Options));
            return;
        }

        var q = state.Current;
        _questionId = q.Id;
        Word = q.Prompt;
        Phonetic = q.Phonetic;
        IsMultipleChoice = string.Equals(q.Kind, TestKinds.Meaning, StringComparison.OrdinalIgnoreCase);
        IsSpelling = !IsMultipleChoice;
        Options = q.Options ?? [];
        Prompt = IsMultipleChoice ? "选出正确的释义" : "拼出这个单词";
        // 选择题给的是英文单词，可以很大；拼写题给的是中文释义，句子长得多，
        // 用 54 号字会直接溢出卡片（用户截图里只剩半句）。拼写题改成 26 号并换行。
        PromptFontSize = IsMultipleChoice ? 54 : 26;
        PromptWrap = IsMultipleChoice
            ? System.Windows.TextWrapping.NoWrap
            : System.Windows.TextWrapping.Wrap;
        Spelling = string.Empty;
        _secondsLeft = q.SecondsLeft > 0 ? q.SecondsLeft : q.SecondsPerQuestion;
        TimerText = $"剩余 {ProgressFormatter.Clock(_secondsLeft)}";
        if (q.SecondsLeft <= 0)
        {
            // 服务端认为这道题已经超时（比如离开页面很久又回来），不能假装还有 20 秒：
            // 直接按超时提交，否则用户选了正确答案也会被判错。
            _ = SubmitAsync(null, null, timedOut: true);
        }

        OnPropertyChanged(nameof(Options));
        OnPropertyChanged(nameof(IsMultipleChoice));
        OnPropertyChanged(nameof(IsSpelling));
        ChooseCommand.NotifyCanExecuteChanged();
        SubmitSpellingCommand.NotifyCanExecuteChanged();
    }

    private async Task OnTickAsync()
    {
        if (Finished || IsBusy)
        {
            return;
        }

        _secondsLeft--;
        TimerText = $"剩余 {ProgressFormatter.Clock(Math.Max(0, _secondsLeft))}";
        if (_secondsLeft <= 0)
        {
            await SubmitAsync(null, null, timedOut: true).ConfigureAwait(true);
        }
    }

    private Task ChooseAsync(string? optionText)
    {
        if (string.IsNullOrEmpty(optionText))
        {
            return Task.CompletedTask;
        }

        var index = Options.IndexOf(optionText);
        return index < 0 ? Task.CompletedTask : SubmitAsync(index, null, false);
    }

    private Task SubmitSpellingAsync()
    {
        if (string.IsNullOrWhiteSpace(Spelling))
        {
            Feedback = "先把单词拼出来。";
            return Task.CompletedTask;
        }

        return SubmitAsync(-1, Spelling.Trim(), false);
    }

    private async Task SubmitAsync(int? optionIndex, string? spelling, bool timedOut)
    {
        if (IsBusy || _questionId is null)
        {
            return;
        }

        IsBusy = true;
        ChooseCommand.NotifyCanExecuteChanged();
        SubmitSpellingCommand.NotifyCanExecuteChanged();
        try
        {
            var elapsed = (int)Math.Clamp((20 - Math.Max(0, _secondsLeft)) * 1000L, 0, 600_000);
            var result = await _host.Connection.AnswerTestAsync(new TestAnswerRequest
            {
                SessionId = SessionId,
                QuestionId = _questionId,
                OptionIndex = optionIndex ?? -1,
                Spelling = spelling ?? string.Empty,
                ElapsedMs = timedOut ? 600_000 : elapsed,
            }).ConfigureAwait(true);

            if (result.TimedOut)
            {
                Feedback = "超时，这题算错。";
            }
            else
            {
                Feedback = result.Correct ? "答对了。" : "答错了。";
            }

            ExpectedText = result.Correct ? string.Empty :
                string.IsNullOrWhiteSpace(result.Expected) ? string.Empty : $"正确答案：{result.Expected}";

            if (result.SessionCompleted || result.Finished)
            {
                // 先把服务端状态套到界面上（结果页要显示真实的答对/答错数，
                // 之前这里直接 return，侧栏数字会停在上一次答题的状态）。
                Apply(result.State);
                if (result.SessionCompleted)
                {
                    _host.OnSessionCompleted();
                }

                return;
            }

            Apply(result.State);
        }
        catch (Exception ex)
        {
            Feedback = MainViewModel.Describe(ex);
        }
        finally
        {
            IsBusy = false;
            ChooseCommand.NotifyCanExecuteChanged();
            SubmitSpellingCommand.NotifyCanExecuteChanged();
        }
    }
}