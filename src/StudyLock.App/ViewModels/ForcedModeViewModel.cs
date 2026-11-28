using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StudyLock.Core.Models;
using StudyLock.Core.Protocol;

namespace StudyLock.App.ViewModels;

/// <summary>管理监督人、任务包和强制模式开关。</summary>
public sealed class ForcedModeViewModel : ObservableObject
{
    private readonly MainViewModel _host;
    public bool RequestClose { get; }

    public ForcedModeViewModel(MainViewModel host, bool requestClose = false)
    {
        _host = host;
        RequestClose = requestClose;
        SelectedInviteValidity = InviteValidityOptions[2];

        RefreshCommand = new AsyncRelayCommand(LoadAsync);
        InviteSupervisorCommand = new AsyncRelayCommand(() => CreateInviteAsync(KeyRole.Supervisor), () => !IsBusy);
        InvitePublisherCommand = new AsyncRelayCommand(() => CreateInviteAsync(KeyRole.Publisher), () => !IsBusy);
        RegisterCommand = new AsyncRelayCommand(RegisterAsync, () => !IsBusy);
        ImportTaskCommand = new AsyncRelayCommand(ImportTaskAsync, () => !IsBusy);
        EnableCommand = new AsyncRelayCommand(EnableAsync, () => CanEnable && !IsBusy);
        CloseChallengeCommand = new AsyncRelayCommand(RequestCloseAsync, () => !IsBusy);
        SubmitCloseCommand = new AsyncRelayCommand(SubmitCloseAsync, () => !IsBusy);
        RevokeCommand = new AsyncRelayCommand(RevokeAsync, () => !IsBusy);
        CopyCommand = new AsyncRelayCommand<string>(CopyAsync);
        HomeCommand = new AsyncRelayCommand(() => host.HomeCommand.ExecuteAsync(null));
    }

    public MainViewModel Host => _host;

    /// <summary>邀请有效期：默认 7 天，最长 30 天。</summary>
    public IReadOnlyList<ChoiceOption<int>> InviteValidityOptions { get; } =
    [
        new(1, "1 天"),
        new(3, "3 天"),
        new(7, "7 天（默认）"),
        new(14, "14 天"),
        new(30, "30 天（上限）"),
    ];

    private ChoiceOption<int> _selectedInviteValidity = null!;

    public ChoiceOption<int> SelectedInviteValidity
    {
        get => _selectedInviteValidity;
        set => SetProperty(ref _selectedInviteValidity, value);
    }
    public ObservableCollection<RegisteredKeyDto> Keys { get; } = [];
    public ObservableCollection<PendingInviteDto> Invites { get; } = [];
    public ObservableCollection<ActiveTaskDto> Tasks { get; } = [];

    private bool _armed;
    public bool Armed
    {
        get => _armed;
        private set
        {
            if (SetProperty(ref _armed, value))
            {
                OnPropertyChanged(nameof(ArmedText));
                OnPropertyChanged(nameof(CanEnable));
                EnableCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string ArmedText => Armed ? "强制模式已开启" : "强制模式未开启";

    private string _deviceId = string.Empty;
    public string DeviceId
    {
        get => _deviceId;
        private set
        {
            if (SetProperty(ref _deviceId, value))
            {
                OnPropertyChanged(nameof(HasDeviceId));
            }
        }
    }

    public bool HasDeviceId => !string.IsNullOrWhiteSpace(DeviceId);

    private string _summary = string.Empty;
    public string Summary
    {
        get => _summary;
        private set => SetProperty(ref _summary, value);
    }

    private string _lockedReason = string.Empty;
    public string LockedReason
    {
        get => _lockedReason;
        private set
        {
            if (SetProperty(ref _lockedReason, value))
            {
                OnPropertyChanged(nameof(HasLockedReason));
            }
        }
    }

    public bool HasLockedReason => !string.IsNullOrWhiteSpace(LockedReason);

    private string _supervisorText = "还没有登记监督人";
    public string SupervisorText
    {
        get => _supervisorText;
        private set
        {
            SetProperty(ref _supervisorText, value);
        }
    }

    private bool _hasSupervisor;
    public bool HasSupervisor
    {
        get => _hasSupervisor;
        private set
        {
            if (SetProperty(ref _hasSupervisor, value))
            {
                OnPropertyChanged(nameof(CanEnable));
                EnableCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool CanEnable => HasSupervisor && !Armed;

    private string _confirmCode = string.Empty;
    public string ConfirmCode
    {
        get => _confirmCode;
        set => SetProperty(ref _confirmCode, value);
    }

    private string _taskCode = string.Empty;
    public string TaskCode
    {
        get => _taskCode;
        set => SetProperty(ref _taskCode, value);
    }

    private string _responseCode = string.Empty;
    public string ResponseCode
    {
        get => _responseCode;
        set => SetProperty(ref _responseCode, value);
    }

    private string _revokeCode = string.Empty;

    /// <summary>解除码（SLD1）：由被解除的监督人/发布人本人用私钥签发。</summary>
    public string RevokeCode
    {
        get => _revokeCode;
        set => SetProperty(ref _revokeCode, value);
    }
    private string _generatedCode = string.Empty;
    public string GeneratedCode
    {
        get => _generatedCode;
        private set
        {
            if (SetProperty(ref _generatedCode, value))
            {
                OnPropertyChanged(nameof(HasGenerated));
            }
        }
    }

    private string _generatedLink = string.Empty;
    public string GeneratedLink
    {
        get => _generatedLink;
        set => SetProperty(ref _generatedLink, value);
    }

    private string _generatedInstructions = string.Empty;
    public string GeneratedInstructions
    {
        get => _generatedInstructions;
        private set => SetProperty(ref _generatedInstructions, value);
    }

    public bool HasGenerated => !string.IsNullOrWhiteSpace(GeneratedCode);

    private CloseChallengeDto? _closeChallenge;
    public CloseChallengeDto? CloseChallenge
    {
        get => _closeChallenge;
        private set
        {
            if (SetProperty(ref _closeChallenge, value))
            {
                OnPropertyChanged(nameof(HasCloseChallenge));
                OnPropertyChanged(nameof(CloseChallengeText));
                OnPropertyChanged(nameof(CloseChallengeInstructions));
            }
        }
    }

    public bool HasCloseChallenge => CloseChallenge is not null;

    public string CloseChallengeText => CloseChallenge is null ? string.Empty : CloseChallenge.ChallengeCode;

    public string CloseChallengeInstructions => CloseChallenge?.Instructions ?? string.Empty;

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

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RefreshCommand.NotifyCanExecuteChanged();
                InviteSupervisorCommand.NotifyCanExecuteChanged();
                InvitePublisherCommand.NotifyCanExecuteChanged();
                RegisterCommand.NotifyCanExecuteChanged();
                ImportTaskCommand.NotifyCanExecuteChanged();
                EnableCommand.NotifyCanExecuteChanged();
                CloseChallengeCommand.NotifyCanExecuteChanged();
                SubmitCloseCommand.NotifyCanExecuteChanged();
                RevokeCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public IAsyncRelayCommand RefreshCommand { get; }
    public IAsyncRelayCommand InviteSupervisorCommand { get; }
    public IAsyncRelayCommand InvitePublisherCommand { get; }
    public IAsyncRelayCommand RegisterCommand { get; }
    public IAsyncRelayCommand ImportTaskCommand { get; }
    public IAsyncRelayCommand EnableCommand { get; }
    public IAsyncRelayCommand CloseChallengeCommand { get; }
    public IAsyncRelayCommand SubmitCloseCommand { get; }
    public IAsyncRelayCommand RevokeCommand { get; }
    public IAsyncRelayCommand<string> CopyCommand { get; }
    public IAsyncRelayCommand HomeCommand { get; }

    public async Task LoadAsync()
    {
        IsBusy = true;
        ErrorMessage = string.Empty;
        try
        {
            var status = await _host.Connection.ForcedStatusAsync().ConfigureAwait(true);
            Apply(status);
        }
        catch (Exception ex)
        {
            ErrorMessage = MainViewModel.Describe(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Apply(ForcedModeStatusDto status)
    {
        Armed = status.ModeEnabled || status.Armed;
        DeviceId = status.DeviceId ?? string.Empty;
        Summary = status.Summary ?? string.Empty;
        LockedReason = status.LockedReason ?? string.Empty;
        HasSupervisor = status.HasSupervisor;
        SupervisorText = status.HasSupervisor
            ? $"已登记监督人 {status.SupervisorCount} 位"
            : "还没有登记监督人";

        Keys.Clear();
        foreach (var key in status.Keys ?? [])
        {
            Keys.Add(key);
        }

        Invites.Clear();
        foreach (var invite in status.PendingInvites ?? [])
        {
            Invites.Add(invite);
        }

        Tasks.Clear();
        foreach (var task in status.Tasks ?? [])
        {
            Tasks.Add(task);
        }

    }

    /// <summary>外部链接（studylock://invite?code=…）打开时，把邀请链接直接显示出来。</summary>
    public void ShowInviteFromLink(string link, string code)
    {
        GeneratedCode = code;
        GeneratedLink = link;
        GeneratedInstructions = "这是一条给监督人的邀请链接。把它发给对方：让对方在浏览器打开邀请页，生成密钥后把 SLC1 确认码发回给你，你再粘贴到下面登记。";
    }
    private async Task CreateInviteAsync(KeyRole role)
    {
        IsBusy = true;
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        try
        {
            var dto = await _host.Connection
                .CreateInvitationAsync(new InviteRequest { Role = role, Name = string.Empty, ValidityDays = SelectedInviteValidity?.Value ?? 0 })
                .ConfigureAwait(true);

            GeneratedCode = dto.Code ?? string.Empty;
            GeneratedLink = dto.Link ?? string.Empty;
            GeneratedInstructions = dto.Instructions ?? string.Empty;
            StatusMessage = dto.Ok
                ? $"已生成{KeyRoleText.Describe(role)}邀请，{dto.ExpiresUtc.ToLocalTime():yyyy-MM-dd HH:mm} 前有效。把链接或邀请码发给对方。"
                : (dto.Error ?? "生成邀请失败。");

            await LoadAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ErrorMessage = MainViewModel.Describe(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RegisterAsync()
    {
        if (string.IsNullOrWhiteSpace(ConfirmCode))
        {
            ErrorMessage = "请先粘贴对方发回来的确认码（SLC1 开头）。";
            return;
        }

        IsBusy = true;
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        try
        {
            var result = await _host.Connection
                .RegisterInvitationAsync(new RegisterInviteRequest { Code = ConfirmCode.Trim() })
                .ConfigureAwait(true);

            if (!result.Ok)
            {
                ErrorMessage = result.Message;
                return;
            }

            StatusMessage = result.Message;
            ConfirmCode = string.Empty;
            await LoadAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ErrorMessage = MainViewModel.Describe(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ImportTaskAsync()
    {
        if (string.IsNullOrWhiteSpace(TaskCode))
        {
            ErrorMessage = "请先粘贴任务码（SLT1 开头）。";
            return;
        }

        IsBusy = true;
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        try
        {
            var result = await _host.Connection
                .ImportTaskAsync(new TaskImportRequest { Code = TaskCode.Trim() })
                .ConfigureAwait(true);

            if (!result.Ok)
            {
                ErrorMessage = result.Message;
                return;
            }

            StatusMessage = result.Message;
            TaskCode = string.Empty;
            await LoadAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ErrorMessage = MainViewModel.Describe(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task EnableAsync()
    {
        IsBusy = true;
        ErrorMessage = StatusMessage = string.Empty;
        try
        {
            var status = await _host.Connection.EnableForcedModeAsync(new ForcedModeEnableRequest()).ConfigureAwait(true);
            Apply(status);
            StatusMessage = "已开启强制模式。开始每日学习或加练时会锁定。";
        }
        catch (Exception ex)
        {
            ErrorMessage = MainViewModel.Describe(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RequestCloseAsync()
    {
        IsBusy = true;
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        try
        {
            CloseChallenge = await _host.Connection.CreateCloseChallengeAsync().ConfigureAwait(true);
            StatusMessage = "把挑战码发给监督人，让他/她打开网页签名，再把应答码整段粘回来。";
        }
        catch (Exception ex)
        {
            ErrorMessage = MainViewModel.Describe(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task SubmitCloseAsync()
    {
        if (CloseChallenge is null)
        {
            ErrorMessage = "请先生成挑战码。";
            return;
        }

        if (string.IsNullOrWhiteSpace(ResponseCode))
        {
            ErrorMessage = "请粘贴监督人发回的应答码（SLU1 开头）。";
            return;
        }

        IsBusy = true;
        ErrorMessage = string.Empty;
        try
        {
            var result = await _host.Connection.SubmitCloseResponseAsync(new CloseSubmitRequest
            {
                SessionId = CloseChallenge.SessionId,
                ResponseCode = ResponseCode.Trim(),
                Reason = "监督人签名解锁",
            }).ConfigureAwait(true);

            if (!result.Released)
            {
                ErrorMessage = result.Message;
                return;
            }

            StatusMessage = result.Message;
            CloseChallenge = null;
            ResponseCode = string.Empty;
            await LoadAsync().ConfigureAwait(true);
            await _host.RefreshAsync(result.Message).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ErrorMessage = MainViewModel.Describe(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RevokeAsync()
    {
        if (string.IsNullOrWhiteSpace(RevokeCode))
        {
            ErrorMessage = "请先粘贴解除码（SLD1 开头）。";
            return;
        }

        IsBusy = true;
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        try
        {
            var result = await _host.Connection
                .RevokeKeyAsync(new RevokeKeyRequest { Code = RevokeCode.Trim() })
                .ConfigureAwait(true);

            RevokeCode = string.Empty;
            StatusMessage = result.Message;
            await LoadAsync().ConfigureAwait(true);
            if (result.Disarmed)
            {
                await _host.RefreshAsync(result.Message).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = MainViewModel.Describe(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private Task CopyAsync(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Task.CompletedTask;
        }

        try
        {
            Clipboard.SetText(text);
            StatusMessage = "已复制到剪贴板。";
        }
        catch (Exception)
        {
            ErrorMessage = "复制失败，请手动选中文本复制。";
        }

        return Task.CompletedTask;
    }

}