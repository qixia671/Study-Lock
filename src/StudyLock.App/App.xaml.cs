using System.Windows;
using System.Windows.Threading;
using StudyLock.App.Services;
using StudyLock.App.ViewModels;
using StudyLock.Core.Security;
using StudyLock.App.Views;

namespace StudyLock.App;

public partial class App : Application
{
    private Mutex? _mutex;
    private IGuardConnection? _connection;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;

        var link = e.Args.FirstOrDefault(a => ProtocolLink.IsLink(a));
        var singleInstance = new Mutex(true, @"Local\StudyLock.App.v1", out var created);
        if (!created)
        {
            singleInstance.Dispose();
            if (!string.IsNullOrWhiteSpace(link))
            {
                var code = ProtocolLink.Normalize(link);
                try
                {
                    Clipboard.SetText(code);
                    MessageBox.Show(
                        "StudyLock 学习界面已经在运行。\n\n链接里的码已复制到剪贴板：请切到已打开的窗口，进入「强制模式」页粘贴。",
                        "StudyLock",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
                catch (Exception)
                {
                    MessageBox.Show(
                        "StudyLock 学习界面已经在运行。\n\n请切到已打开的窗口，进入「强制模式」页手动粘贴链接内容。",
                        "StudyLock",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
            }
            else
            {
                MessageBox.Show("StudyLock 学习界面已经在运行。", "StudyLock", MessageBoxButton.OK, MessageBoxImage.Information);
            }

            Shutdown(0);
            return;
        }

        _mutex = singleInstance;
        _ = StartAsync(link);
    }

    private async Task StartAsync(string? link)
    {
        try
        {
            _connection = await GuardConnectionFactory.ConnectAsync().ConfigureAwait(true);
            var viewModel = new MainViewModel(_connection);
            var window = new MainWindow { DataContext = viewModel };
            MainWindow = window;
            window.Show();
            await viewModel.InitializeAsync().ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(link))
            {
                await viewModel.HandleProtocolLinkAsync(link).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"学习界面启动失败：\n\n{ex.Message}\n\n如果是服务模式，请确认 StudyLock 守卫服务已启动。",
                "StudyLock",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // 锁定期间绝不能因为一个未处理异常把窗口崩掉——留着比崩掉更接近需求。
        e.Handled = true;
        if (MainWindow?.DataContext is MainViewModel vm)
        {
            vm.ReportUnexpected(e.Exception);
        }
        else
        {
            MessageBox.Show(e.Exception.Message, "StudyLock", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _connection?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception)
        {
        }

        _mutex?.ReleaseMutex();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}