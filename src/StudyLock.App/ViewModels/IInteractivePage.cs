namespace StudyLock.App.ViewModels;

/// <summary>
/// 带本地计时器的页面。离开页面（MainViewModel.CurrentPage 被替换）时必须停止计时，
/// 否则会在后台继续倒数，甚至把用户根本没在看的题目判成超时。
/// </summary>
public interface IInteractivePage
{
    void Deactivate();
}