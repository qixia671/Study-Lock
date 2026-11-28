using System.ComponentModel;
using System.Windows;
using StudyLock.App.Services;
using StudyLock.App.ViewModels;

namespace StudyLock.App.Views;

public partial class MainWindow : Window
{
    private readonly LockWindowController _lockController;
    private MainViewModel? _viewModel;

    public MainWindow()
    {
        InitializeComponent();
        _lockController = new LockWindowController(this);
        DataContextChanged += OnDataContextChanged;
        Closing += OnClosing;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.LockChanged -= OnLockChanged;
        }

        _viewModel = DataContext as MainViewModel;
        if (_viewModel is not null)
        {
            _viewModel.LockChanged += OnLockChanged;
            _lockController.Apply(_viewModel.IsLocked);
        }
    }

    private void OnLockChanged(object? sender, EventArgs e)
        => _lockController.Apply(_viewModel?.IsLocked == true);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        TryEnableDarkTitleBar();
    }

    /// <summary>让系统标题栏变成深色，避免深色界面顶着一条刺眼的白色标题栏。</summary>
    private void TryEnableDarkTitleBar()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var enabled = 1;
        var hr = DwmSetWindowAttribute(hwnd, 20, ref enabled, sizeof(int));
        if (hr != 0)
        {
            DwmSetWindowAttribute(hwnd, 19, ref enabled, sizeof(int));
        }
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_viewModel?.IsLocked == true)
        {
            e.Cancel = true;
            _viewModel.Exit();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.LockChanged -= OnLockChanged;
        }

        _lockController.Dispose();
        base.OnClosed(e);
    }
}