using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StudyLock.App.Services;
using StudyLock.App.Views;
using StudyLock.Core.Models;
using StudyLock.Core.Protocol;
using StudyLock.Core.Security;
using StudyLock.Engine.Guard;

namespace StudyLock.App.ViewModels;

/// <summary>
/// 顶层协调者：持有连接、当前页面、心跳循环与锁定状态。
/// 界面按设计稿分成「今日 / 词库 / 进度 / 设置」四个标签，锁定期间整窗换成锁定屏。
/// </summary>
public sealed class MainViewModel : ObservableObject
{
    private readonly DispatcherTimer _heartbeatTimer;
    private SessionViewDto? _view;
    private int _beatCount;

    public MainViewModel(IGuardConnection connection)
    {
        Connection = connection;
        _heartbeatTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2),
        };
        _heartbeatTimer.Tick += async (_, _) => await BeatAsync().ConfigureAwait(true);

        TodayCommand = new AsyncRelayCommand(ShowTodayAsync);
        DecksCommand = new AsyncRelayCommand(ShowDecksAsync);
        StatsCommand = new AsyncRelayCommand(ShowStatsAsync);
        SettingsCommand = new AsyncRelayCommand(ShowSettingsAsync);
        ForcedModeCommand = new AsyncRelayCommand(ShowForcedModeAsync);
        MemorizeCommand = new AsyncRelayCommand(EnterMemorizeAsync);
        TestCommand = new AsyncRelayCommand(EnterTestAsync);
        HomeCommand = new AsyncRelayCommand(ShowTodayAsync);
        ExitCommand = new RelayCommand(Exit);
    }

    public IGuardConnection Connection { get; }

    internal AppPreferences Preferences { get; private set; } = AppPreferences.Load();

    internal void SavePreferences(AppPreferences preferences)
    {
        preferences.Save();
        Preferences = preferences;
    }

    public string Brand => "背词锁";

    public string BrandSub => "英语词汇";

    public string ModeName => Connection.ModeName;

    /// <summary>
    /// 构建时间戳：用来分辨"我看到的到底是哪一版"。
    /// 更新后如果这里没变，说明运行的不是刚发布的 exe。
    /// </summary>
    public string BuildStamp
    {
        get
        {
            try
            {
                var path = typeof(MainViewModel).Assembly.Location;
                var stamp = File.GetLastWriteTime(path);
                return "构建 " + stamp.ToString("yyyy-MM-dd HH:mm");
            }
            catch (IOException)
            {
                return "构建时间未知";
            }
        }
    }

    public bool ServiceAvailable => Connection.ServiceBacked;

    /// <summary>每日背诵词量（来自引擎设置，首页与契约页都用它做默认值）。</summary>
    public int DailyWords { get; private set; } = 30;

    public int ArmLimitMinutes { get; private set; } = 240;

    public long ArmRemainingMs { get; private set; }

    /// <summary>今天的任务是否已完成（完成后武装解除，今日页显示"已完成"）。</summary>
    public bool TodayCompleted { get; private set; }

    public bool AutoRearmDaily { get; private set; } = true;

    private void ApplyBootstrap(BootstrapDto bootstrap)
    {
        DailyWords = bootstrap.DailyWords > 0 ? bootstrap.DailyWords : 30;
        ArmLimitMinutes = bootstrap.ArmLimitMinutes;
        ArmRemainingMs = bootstrap.ArmRemainingMs;
        TodayCompleted = bootstrap.TodayCompleted;
        AutoRearmDaily = bootstrap.AutoRearmDaily;
    }

    public string WindowTitle => "背词锁 · 英语词汇";

    public string ModeBadge => IsLocked
        ? "强制模式 · 已锁定"
        : ServiceAvailable ? "强制模式" : "本机守护";

    private object? _currentPage;
    public object? CurrentPage
    {
        get => _currentPage;
        private set
        {
            // 切页前先让旧页面停掉自己的计时器：测试页在后台会把题目判成超时，
            // 背诵页/锁定页的倒计时也没必要继续跑。
            if (!ReferenceEquals(_currentPage, value) && _currentPage is IInteractivePage leaving)
            {
                leaving.Deactivate();
            }

            SetProperty(ref _currentPage, value);
        }
    }

    private int _tabIndex;
    /// <summary>0 今日 / 1 词库 / 2 进度 / 3 设置。</summary>
    public int TabIndex
    {
        get => _tabIndex;
        private set => SetProperty(ref _tabIndex, value);
    }

    private bool _isLocked;
    public bool IsLocked
    {
        get => _isLocked;
        private set
        {
            if (SetProperty(ref _isLocked, value))
            {
                OnPropertyChanged(nameof(ShowNav));
                OnPropertyChanged(nameof(ShowCloseButton));
                OnPropertyChanged(nameof(ModeBadge));
                LockChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <summary>锁定期间隐藏顶部导航，只留锁定屏。</summary>
    public bool ShowNav => !IsLocked;

    public bool ShowCloseButton => !IsLocked;

    public event EventHandler? LockChanged;

    private string _statusMessage = string.Empty;
    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    private string _errorMessage = string.Empty;
    public string ErrorMessage
    {
        get => _errorMessage;
        private set => SetProperty(ref _errorMessage, value);
    }

    public IAsyncRelayCommand TodayCommand { get; }

    public IAsyncRelayCommand DecksCommand { get; }

    public IAsyncRelayCommand StatsCommand { get; }

    public IAsyncRelayCommand SettingsCommand { get; }

    public IAsyncRelayCommand ForcedModeCommand { get; }

    public IAsyncRelayCommand MemorizeCommand { get; }

    public IAsyncRelayCommand TestCommand { get; }

    public IAsyncRelayCommand HomeCommand { get; }

    public IRelayCommand ExitCommand { get; }

    public SessionViewDto? CurrentView => _view;

    public async Task InitializeAsync()
    {
        await RefreshAsync("准备就绪。").ConfigureAwait(true);
        _heartbeatTimer.Start();
    }

    /// <summary>重新读一次状态，并决定停在哪个页面（锁定屏 / 今日）。</summary>
    public async Task RefreshAsync(string? status = null)
    {
        try
        {
            ErrorMessage = string.Empty;
            var bootstrap = await Connection.BootstrapAsync().ConfigureAwait(true);
            ApplyBootstrap(bootstrap);

            if (bootstrap.HasActiveSession)
            {
                var view = await Connection.ViewAsync().ConfigureAwait(true);
                if (view is not null)
                {
                    _view = view;
                    IsLocked = view.IsLocked;
                    if (IsLocked)
                    {
                        CurrentPage = new LockViewModel(this, view);
                    }
                    else
                    {
                        await ShowTodayAsync().ConfigureAwait(true);
                    }

                    if (status is not null)
                    {
                        StatusMessage = status;
                    }

                    return;
                }
            }

            _view = null;
            IsLocked = false;
            await ShowTodayAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ErrorMessage = Describe(ex);
        }
    }

    public async Task ShowTodayAsync()
    {
        TabIndex = 0;
        try
        {
            var bootstrap = await Connection.BootstrapAsync().ConfigureAwait(true);
            ApplyBootstrap(bootstrap);
            var view = bootstrap.HasActiveSession
                ? _view ?? await Connection.ViewAsync().ConfigureAwait(true)
                : null;
            _view = view;
            IsLocked = view?.IsLocked == true;

            var page = new TodayViewModel(this, bootstrap);
            CurrentPage = page;
            await page.LoadAsync(view).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ErrorMessage = Describe(ex);
        }
    }

    private async Task ShowDecksAsync()
    {
        TabIndex = 1;
        try
        {
            var page = new DecksViewModel(this);
            CurrentPage = page;
            await page.LoadAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ErrorMessage = Describe(ex);
        }
    }

    private async Task ShowStatsAsync()
    {
        TabIndex = 2;
        try
        {
            var page = new StatsViewModel(this);
            CurrentPage = page;
            await page.LoadAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ErrorMessage = Describe(ex);
        }
    }

    private async Task ShowSettingsAsync()
    {
        TabIndex = 3;
        try
        {
            var page = new SettingsViewModel(this);
            CurrentPage = page;
            await page.LoadAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ErrorMessage = Describe(ex);
        }
    }

    public Task ShowForcedModeAsync() => ShowForcedModeAsync(requestClose: false);

    internal async Task ShowForcedModeAsync(bool requestClose)
    {
        TabIndex = 3;
        try
        {
            var page = new ForcedModeViewModel(this, requestClose);
            CurrentPage = page;
            await page.LoadAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ErrorMessage = Describe(ex);
        }
    }

    /// <summary>确保有一个进行中的会话（还没开启强制模式时，这里会报 not_armed）。</summary>
    public async Task<SessionViewDto?> EnsureSessionAsync(bool repeatDailyTask = false, int? extraNewWords = null)
    {
        if (_view is not null && extraNewWords is null)
        {
            return _view;
        }

        try
        {
            var view = await Connection.StartSessionAsync(new StartSessionRequest
            {
                UseLearningDefaults = true,
                RepeatDailyTask = repeatDailyTask,
                ExtraNewWords = extraNewWords,
            })
                .ConfigureAwait(true);

            _view = view;
            IsLocked = view.IsLocked;
            return view;
        }
        catch (Exception ex)
        {
            ErrorMessage = Describe(ex);
            return null;
        }
    }

    public Task EnterMemorizeAsync() => EnterMemorizeAsync(repeatDailyTask: false);

    internal async Task EnterMemorizeAsync(bool repeatDailyTask, int? extraNewWords = null)
    {
        try
        {
            ErrorMessage = string.Empty;
            var view = await EnsureSessionAsync(repeatDailyTask, extraNewWords).ConfigureAwait(true);
            if (view is null)
            {
                return;
            }

            var page = new MemorizeViewModel(this, view);
            CurrentPage = page;
        }
        catch (Exception ex)
        {
            ErrorMessage = Describe(ex);
        }
    }

    public async Task EnterTestAsync()
    {
        try
        {
            ErrorMessage = string.Empty;
            var view = await EnsureSessionAsync().ConfigureAwait(true);
            if (view is null)
            {
                return;
            }

            var state = await Connection.StartTestAsync(view.Session.Id).ConfigureAwait(true);
            var page = new TestViewModel(this, state);
            CurrentPage = page;
        }
        catch (Exception ex) when (ErrorCode(ex) is "review_required" or "test_not_ready")
        {
            // 测试还没开放：不要让人卡在锁定屏里找不到下一步 —— 直接送到背词页，
            // 并把原因写在页面上（锁定时顶栏和底栏都是隐藏的）。
            var message = Describe(ex);
            ErrorMessage = message;
            if (CurrentPage is LockViewModel lockPage)
            {
                lockPage.Notice(message);
            }

            await EnterMemorizeAsync().ConfigureAwait(true);
            if (CurrentPage is MemorizeViewModel memorize)
            {
                memorize.Notice(message);
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = Describe(ex);
        }
    }

    private static string? ErrorCode(Exception ex) => ex switch
    {
        GuardClientException g => g.Code,
        GuardException e => e.Code,
        _ => null,
    };

    /// <summary>答题页用完一题后刷新一次会话视图，供背词页/今日页更新。</summary>
    public async Task<SessionViewDto?> ReloadViewAsync()
    {
        try
        {
            var view = await Connection.ViewAsync().ConfigureAwait(true);
            if (view is not null)
            {
                _view = view;
                IsLocked = view.IsLocked;
            }

            return view;
        }
        catch (Exception ex)
        {
            ErrorMessage = Describe(ex);
            return null;
        }
    }

    private async Task BeatAsync()
    {
        if (_view is null)
        {
            return;
        }

        try
        {
            var sessionId = _view.Session.Id;
            if (string.IsNullOrEmpty(sessionId))
            {
                return;
            }

            var idle = IdleMonitor.GetIdleSeconds();
            var result = await Connection
                .HeartbeatAsync(sessionId, Environment.TickCount64, idle)
                .ConfigureAwait(true);

            if (CurrentPage is MemorizeViewModel memorize)
            {
                memorize.ApplyHeartbeat(result);
            }
            else if (CurrentPage is TestViewModel test)
            {
                test.ApplyHeartbeat(result);
            }

            if (!result.Active || result.ForceQuit)
            {
                await SessionEndedAsync(result.Message ?? "本次会话已结束。").ConfigureAwait(true);
                return;
            }

            _beatCount++;
            if (_beatCount % 5 == 0)
            {
                var view = await ReloadViewAsync().ConfigureAwait(true);
                if (view is not null)
                {
                    if (CurrentPage is MemorizeViewModel m && !m.IsBusy)
                    {
                        m.Apply(view);
                    }
                    else if (CurrentPage is LockViewModel l && view.IsLocked)
                    {
                        l.Apply(view);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = Describe(ex);
        }
    }

    private async Task EndByServerAsync(string message)
    {
        _view = null;
        IsLocked = false;
        StatusMessage = message;
        await ShowTodayAsync().ConfigureAwait(true);
    }

    /// <summary>界面侧确认会话已经结束（放弃/紧急出口/完成之后调用）。</summary>
    public async Task SessionEndedAsync(string message)
    {
        try
        {
            var bootstrap = await Connection.BootstrapAsync().ConfigureAwait(true);
            if (bootstrap.HasActiveSession)
            {
                var view = await Connection.ViewAsync().ConfigureAwait(true);
                if (view is not null)
                {
                    _view = view;
                    IsLocked = view.IsLocked;
                    return;
                }
            }

            await EndByServerAsync(message).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ErrorMessage = Describe(ex);
        }
    }

    public void OnSessionCompleted()
        => _ = SessionEndedAsync(_view?.Session switch
        {
            { IsExtraStudy: true } => "加练测试已通过。",
            { IsDailyReview: true } => "这轮复习完成了。",
            _ => "今天的学习目标完成了。",
        });

    /// <summary>处理 studylock://invite?code=… 与 studylock://task?code=… 这类外部链接。</summary>
    public async Task HandleProtocolLinkAsync(string link)
    {
        var action = ProtocolLink.ActionOf(link);
        var code = ProtocolLink.Normalize(link);
        if (string.IsNullOrWhiteSpace(code))
        {
            StatusMessage = "这个链接里没有可用的码。";
            return;
        }

        if (action is not ("invite" or "task"))
        {
            StatusMessage = "无法识别的链接：它既不是邀请链接，也不是任务包链接。";
            return;
        }

        if (IsLocked)
        {
            TryCopyToClipboard(code);
            StatusMessage = "学习会话进行中：链接里的码已复制到剪贴板，结束后到「设置 · 监督人」粘贴。";
            return;
        }

        try
        {
            ErrorMessage = string.Empty;
            var page = new ForcedModeViewModel(this);
            CurrentPage = page;
            await page.LoadAsync().ConfigureAwait(true);
            if (action == "invite")
            {
                page.ShowInviteFromLink(link, code);
                StatusMessage = "这是给监督人的邀请链接：发给对方，等对方发回 SLC1 确认码后再来登记。";
            }
            else
            {
                page.TaskCode = code;
                StatusMessage = "已从任务包链接填入任务码：点「导入任务包」即可。";
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = Describe(ex);
        }
    }

    private static void TryCopyToClipboard(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception)
        {
            // 剪贴板被别的进程占用时不算错误。
        }
    }

    public async Task ShowAbandonDialogAsync()
    {
        var window = new AbandonWindow(Connection) { Owner = Application.Current.MainWindow };
        var ok = window.ShowDialog() == true;
        if (ok)
        {
            await SessionEndedAsync("你已放弃本次契约，本次违约已记录。").ConfigureAwait(true);
        }
    }


    /// <summary>
    /// 一次性解锁码：监督人提前签好的 SLK1 码，本人自己贴进来即可解开。
    /// 这条路径不要求此刻联得上监督人——这正是它存在的理由。
    /// </summary>
    public async Task ShowUnlockCodeDialogAsync()
    {
        var window = new UnlockCodeWindow(Connection) { Owner = Application.Current.MainWindow };
        var ok = window.ShowDialog() == true;
        if (ok)
        {
            await SessionEndedAsync("已用一次性解锁码解开，本次违约已记录，这张码已作废。").ConfigureAwait(true);
        }
    }

    public void Exit()
    {
        if (IsLocked)
        {
            StatusMessage = "锁定期间不能退出。请完成今日任务，或使用界面上的合法出口。";
            return;
        }

        _heartbeatTimer.Stop();
        Application.Current.Shutdown(0);
    }

    public void ReportUnexpected(Exception ex)
    {
        ErrorMessage = $"发生意外错误（已拦截，窗口继续运行）：{Describe(ex)}";
    }

    public static string Describe(Exception ex) => ex switch
    {
        GuardClientException g => string.IsNullOrWhiteSpace(g.Code) ? g.Message : $"{g.Message}（{g.Code}）",
        InvalidOperationException => ex.Message,
        IOException => $"与守卫服务的连接中断：{ex.Message}",
        _ => ex.Message,
    };
}