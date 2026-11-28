using System.Windows;
using StudyLock.App.Services;
using StudyLock.App.ViewModels;
using StudyLock.Core.Protocol;

namespace StudyLock.App.Views;

/// <summary>
/// 一次性解锁码：监督人提前用私钥签好的 SLK1 码。
/// 被锁在电脑前的人不需要联网找人，把手里的一张码贴进来即可；
/// 校验（签名、设备、过期、是否用过）全在服务端做。
/// </summary>
public partial class UnlockCodeWindow : Window
{
    private readonly IGuardConnection _connection;
    private bool _submitting;

    public UnlockCodeWindow(IGuardConnection connection)
    {
        InitializeComponent();
        _connection = connection;
        Loaded += (_, _) => CodeBox.Focus();
    }

    private async void OnSubmitClick(object sender, RoutedEventArgs e)
    {
        if (_submitting)
        {
            return;
        }

        var code = CodeBox.Text.Trim();
        if (code.Length == 0)
        {
            ShowError("请先把监督人给你的解锁码贴进来（SLK1 开头）。");
            return;
        }

        _submitting = true;
        SubmitButton.IsEnabled = false;
        ErrorText.Visibility = Visibility.Collapsed;
        try
        {
            var result = await _connection.UnlockWithTicketAsync(new UnlockTicketRequest { Code = code })
                .ConfigureAwait(true);
            if (result.Released)
            {
                MessageBox.Show(
                    this,
                    result.Message,
                    "已解锁",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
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
            SubmitButton.IsEnabled = true;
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