using System.Windows;
using System.Windows.Threading;
using StudyLock.App.Services;
using StudyLock.App.ViewModels;
using StudyLock.Core.Protocol;

namespace StudyLock.App.Views;

/// <summary>
/// 放弃流程：必须走完冷静期、必须手打理由，才允许结束会话。
/// 倒计时以服务端返回的 CooldownRemainingMs 为准（界面时间可以骗，服务端时间不能）。
/// </summary>
public partial class AbandonWindow : Window
{
    private const int MinReasonLength = 15;

    private readonly IGuardConnection _connection;
    private readonly DispatcherTimer _timer;
    private AbandonStateDto _state = new();
    private bool _submitting;

    public AbandonWindow(IGuardConnection connection)
    {
        InitializeComponent();
        _connection = connection;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += async (_, _) => await RefreshAsync().ConfigureAwait(true);
        Loaded += async (_, _) => await RefreshAsync().ConfigureAwait(true);
        Closed += (_, _) => _timer.Stop();
    }

    private async Task RefreshAsync()
    {
        try
        {
            _state = await _connection.AbandonStateAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ShowError(MainViewModel.Describe(ex));
            return;
        }

        if (_state is null)
        {
            return;
        }

        if (_state.CooldownRemainingMs > 0)
        {
            var span = TimeSpan.FromMilliseconds(_state.CooldownRemainingMs);
            CooldownText.Text = $"冷静期剩余 {(int)span.TotalMinutes:00}:{span.Seconds:00}，到时间后才能确认放弃。";
            if (!_timer.IsEnabled)
            {
                _timer.Start();
            }
        }
        else if (_state.Pending)
        {
            CooldownText.Text = "冷静期已结束。写好理由就可以确认放弃。";
            _timer.Stop();
        }
        else
        {
            CooldownText.Text = _state.Message ?? "放弃流程尚未开始，正在启动…";
            if (!_timer.IsEnabled)
            {
                _timer.Start();
            }

            try
            {
                _state = await _connection.StartAbandonAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                ShowError(MainViewModel.Describe(ex));
            }
        }

        UpdateConfirmEnabled();
    }

    private void OnReasonChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        => UpdateConfirmEnabled();

    private void UpdateConfirmEnabled()
    {
        var reason = ReasonBox.Text.Trim();
        ConfirmButton.IsEnabled = !_submitting && _state.CanConfirm && reason.Length >= MinReasonLength;
    }

    private async void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (_submitting)
        {
            return;
        }

        var reason = ReasonBox.Text.Trim();
        if (reason.Length < MinReasonLength)
        {
            ShowError($"理由太短了，至少 {MinReasonLength} 个字。");
            return;
        }

        _submitting = true;
        UpdateConfirmEnabled();
        try
        {
            var result = await _connection.ConfirmAbandonAsync(reason).ConfigureAwait(true);
            if (result.Ok)
            {
                DialogResult = true;
                Close();
                return;
            }

            ShowError(result.Message);
        }
        catch (Exception ex)
        {
            ShowError(MainViewModel.Describe(ex));
        }
        finally
        {
            _submitting = false;
            UpdateConfirmEnabled();
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}