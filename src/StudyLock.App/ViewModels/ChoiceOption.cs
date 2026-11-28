namespace StudyLock.App.ViewModels;

/// <summary>下拉框里的一项：值 + 给人看的文字。</summary>
public sealed record ChoiceOption<T>(T Value, string Text);