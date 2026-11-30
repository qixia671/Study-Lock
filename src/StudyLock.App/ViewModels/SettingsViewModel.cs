using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StudyLock.App.Services;
using StudyLock.Core.Models;
using StudyLock.Core.Protocol;

namespace StudyLock.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly MainViewModel _host;
    private bool _legacyAutoRearm;

    public SettingsViewModel(MainViewModel host)
    {
        _host = host;
        var preferences = host.Preferences;
        ShowPhonetic = preferences.ShowPhonetic;
        ShowExamples = preferences.ShowExamples;
        SpeechRate = SpeechRates.MinBy(option => Math.Abs(option.Value - preferences.SpeechRate))!;
        ApplyLearning(host.DailyWords, host.ArmLimitMinutes, host.AutoRearmDaily);
        SelectedTestMode = TestModes[0];
        SelectedStudyOrder = StudyOrders[0];

        ToggleModeCommand = new AsyncRelayCommand(() => _host.ShowForcedModeAsync(requestClose: ModeEnabled), () => ModeLoaded && !IsBusy);
        SaveLearningCommand = new AsyncRelayCommand(SaveLearningAsync, () => ModeLoaded && !IsBusy);
        SaveGeneralCommand = new RelayCommand(SaveGeneral);
    }

    public string BuildStamp => _host.BuildStamp;

    public IAsyncRelayCommand ToggleModeCommand { get; }

    public IAsyncRelayCommand SaveLearningCommand { get; }

    public IRelayCommand SaveGeneralCommand { get; }

    public IAsyncRelayCommand OpenForcedModeCommand => _host.ForcedModeCommand;

    public ObservableCollection<ChoiceOption<int>> DailyWordOptions { get; } =
    [
        new(10, "10 个 / 天"), new(15, "15 个 / 天"), new(20, "20 个 / 天"), new(30, "30 个 / 天（推荐）"),
        new(40, "40 个 / 天"), new(50, "50 个 / 天"), new(80, "80 个 / 天"),
    ];

    public ObservableCollection<ChoiceOption<int>> ArmLimitOptions { get; } =
    [
        new(60, "1 小时"), new(90, "1 小时 30 分"), new(120, "2 小时"), new(180, "3 小时"),
        new(240, "4 小时（推荐）"), new(360, "6 小时"), new(480, "8 小时"), new(0, "不限"),
    ];

    public IReadOnlyList<ChoiceOption<StudyOrder>> StudyOrders { get; } =
        [new(StudyOrder.Sequential, "顺序模式"), new(StudyOrder.Shuffled, "乱序模式")];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StudyOrderDescription))]
    public partial ChoiceOption<StudyOrder> SelectedStudyOrder { get; set; }

    public string StudyOrderDescription => SelectedStudyOrder?.Value == StudyOrder.Shuffled
        ? "从整个词库的未学词中随机抽取新词。"
        : "按词库中的原始顺序出词。";

    public IReadOnlyList<ChoiceOption<TestQuestionKind>> TestModes { get; } =
        [new(TestQuestionKind.Meaning, "词义模式"), new(TestQuestionKind.Spelling, "拼写模式")];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TestModeDescription))]
    public partial ChoiceOption<TestQuestionKind> SelectedTestMode { get; set; }

    public string TestModeDescription => SelectedTestMode?.Value == TestQuestionKind.Spelling
        ? "看释义，输入对应的英文单词。"
        : "看英文单词，从选项中选择正确的释义。";

    public IReadOnlyList<ChoiceOption<int>> SpeechRates { get; } =
        [new(-3, "较慢"), new(0, "正常"), new(3, "较快")];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModeText), nameof(ModeHint))]
    public partial bool ModeEnabled { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModeText), nameof(ModeHint))]
    [NotifyCanExecuteChangedFor(nameof(ToggleModeCommand), nameof(SaveLearningCommand))]
    public partial bool ModeLoaded { get; private set; }

    public string ModeText => !ModeLoaded ? "状态未读取" : ModeEnabled ? "已开启" : "已关闭";

    public string ModeHint => !ModeLoaded ? "等待守卫返回状态。"
        : ModeEnabled ? "提前关闭时，请由监督人签名确认。"
        : "登记监督人后，开始学习或加练时会锁定。";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ToggleModeCommand), nameof(SaveLearningCommand))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial ChoiceOption<int> SelectedDailyWords { get; set; }

    [ObservableProperty]
    public partial ChoiceOption<int> SelectedArmLimit { get; set; }

    [ObservableProperty]
    public partial bool ShowPhonetic { get; set; }

    [ObservableProperty]
    public partial bool ShowExamples { get; set; }

    [ObservableProperty]
    public partial ChoiceOption<int> SpeechRate { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string ErrorMessage { get; private set; } = string.Empty;

    public async Task LoadAsync()
    {
        ErrorMessage = string.Empty;
        try
        {
            var bootstrap = await _host.Connection.BootstrapAsync().ConfigureAwait(true);
            ApplyLearning(bootstrap.DailyWords, bootstrap.ArmLimitMinutes, bootstrap.AutoRearmDaily);
            SelectedTestMode = TestModes.FirstOrDefault(option => option.Value == bootstrap.TestMode) ?? TestModes[0];
            SelectedStudyOrder = StudyOrders.FirstOrDefault(option => option.Value == bootstrap.StudyOrder) ?? StudyOrders[0];
            var forced = await _host.Connection.ForcedStatusAsync().ConfigureAwait(true);
            ModeEnabled = forced.ModeEnabled || forced.Armed;
            ModeLoaded = true;
        }
        catch (Exception ex)
        {
            ErrorMessage = MainViewModel.Describe(ex);
        }
    }

    private void ApplyLearning(int words, int limit, bool rearm)
    {
        SelectedDailyWords = EnsureOption(DailyWordOptions, words, $"{words} 个 / 天");
        SelectedArmLimit = EnsureOption(ArmLimitOptions, limit, $"{limit} 分钟");
        _legacyAutoRearm = rearm;
    }

    private static ChoiceOption<int> EnsureOption(ObservableCollection<ChoiceOption<int>> options, int value, string label)
    {
        var existing = options.FirstOrDefault(option => option.Value == value);
        if (existing is not null)
        {
            return existing;
        }

        var option = new ChoiceOption<int>(value, label);
        options.Add(option);
        return option;
    }

    private async Task SaveLearningAsync()
    {
        ErrorMessage = StatusMessage = string.Empty;
        IsBusy = true;
        try
        {
            var result = await _host.Connection.SetLearningSettingsAsync(new LearningSettingsDto
            {
                DailyWords = SelectedDailyWords.Value,
                ArmLimitMinutes = SelectedArmLimit.Value,
                AutoRearmDaily = _legacyAutoRearm,
                TestMode = SelectedTestMode.Value,
                StudyOrder = SelectedStudyOrder.Value,
            }).ConfigureAwait(true);
            ApplyLearning(result.DailyWords, result.ArmLimitMinutes, result.AutoRearmDaily);
            StatusMessage = result.Message ?? "学习设置已保存。";
            if (result.TestMode is { } mode)
            {
                SelectedTestMode = TestModes.First(option => option.Value == mode);
                StatusMessage += $"下次测试使用{SelectedTestMode.Text}。";
            }

            if (result.StudyOrder is { } order)
            {
                SelectedStudyOrder = StudyOrders.First(option => option.Value == order);
                StatusMessage += $"下轮背词使用{SelectedStudyOrder.Text}。";
            }

            if (result.TestMode is null || result.StudyOrder is null)
            {
                ErrorMessage = "守卫服务版本较旧。请更新守卫服务后重试。";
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

    private void SaveGeneral()
    {
        ErrorMessage = StatusMessage = string.Empty;
        try
        {
            _host.SavePreferences(new AppPreferences
            {
                ShowPhonetic = ShowPhonetic,
                ShowExamples = ShowExamples,
                SpeechRate = SpeechRate.Value,
            });
            StatusMessage = "常规设置已保存。";
        }
        catch (Exception ex)
        {
            ErrorMessage = MainViewModel.Describe(ex);
        }
    }
}
