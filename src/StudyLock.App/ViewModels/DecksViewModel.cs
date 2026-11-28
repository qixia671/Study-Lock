using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using StudyLock.Core.Import;
using StudyLock.Core.Protocol;

namespace StudyLock.App.ViewModels;

/// <summary>词库页（设计稿第 5 页）：词库列表 + 导入词表。</summary>
public sealed partial class DecksViewModel : ObservableObject
{
    private readonly MainViewModel _host;
    private string? _fileText;

    public DecksViewModel(MainViewModel host)
    {
        _host = host;
        FileName = "还没有选择文件";
        PreviewHeader = string.Empty;
        CheckResult = "选择 TXT、CSV 或 JSON 文件后可预览词条。";
        DeckName = string.Empty;
        StatusMessage = string.Empty;
        ErrorMessage = string.Empty;

        PickFileCommand = new RelayCommand(PickFile, () => !IsBusy);
        ImportCommand = new AsyncRelayCommand(ImportAsync, () => _fileText is not null && !IsBusy);
        RefreshCommand = new AsyncRelayCommand(LoadAsync);
        SelectDeckCommand = new AsyncRelayCommand<string>(SelectDeckAsync, id => !IsBusy && !string.IsNullOrWhiteSpace(id));
        DeleteDeckCommand = new AsyncRelayCommand<DeckRow>(DeleteDeckAsync, deck => !IsBusy && deck is { CanDelete: true });
    }

    public ObservableCollection<DeckRow> Decks { get; } = [];

    [ObservableProperty]
    public partial string FileName { get; private set; }

    [ObservableProperty]
    public partial bool HasFile { get; private set; }

    [ObservableProperty]
    public partial string PreviewHeader { get; private set; }

    public ObservableCollection<string> PreviewRows { get; } = [];

    [ObservableProperty]
    public partial string CheckResult { get; private set; }

    [ObservableProperty]
    public partial string DeckName { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; private set; }

    [ObservableProperty]
    public partial string ErrorMessage { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ImportCommand), nameof(PickFileCommand), nameof(SelectDeckCommand), nameof(DeleteDeckCommand))]
    public partial bool IsBusy { get; private set; }

    public IRelayCommand PickFileCommand { get; }

    public IAsyncRelayCommand ImportCommand { get; }

    public IAsyncRelayCommand RefreshCommand { get; }

    public IAsyncRelayCommand<string> SelectDeckCommand { get; }

    public IAsyncRelayCommand<DeckRow> DeleteDeckCommand { get; }

    public async Task LoadAsync()
    {
        try
        {
            var decks = await _host.Connection.DecksAsync().ConfigureAwait(true);
            Decks.Clear();
            foreach (var deck in decks)
            {
                Decks.Add(new DeckRow
                {
                    Id = deck.Id,
                    Name = deck.Name,
                    IsSelected = deck.IsSelected,
                    CanDelete = !deck.IsBuiltIn,
                    CountText = $"{deck.CardCount} 张卡片",
                    DetailText = deck.IsBuiltIn
                        ? $"内置词库 · 已掌握 {deck.MasteredCount}"
                        : $"导入于 {deck.ImportedUtc.ToLocalTime():yyyy-MM-dd} · 已掌握 {deck.MasteredCount}",
                });
            }

            if (decks.Count == 0)
            {
                StatusMessage = "还没有词库。导入一份词表就能开始。";
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = MainViewModel.Describe(ex);
        }
    }

    private Task SelectDeckAsync(string? id) => string.IsNullOrWhiteSpace(id) ? Task.CompletedTask
        : RunDeckActionAsync(() => _host.Connection.SelectDeckAsync(new DeckSelectionRequest { DeckId = id }));

    private Task DeleteDeckAsync(DeckRow? deck)
    {
        if (deck is not { CanDelete: true })
        {
            return Task.CompletedTask;
        }

        var choice = MessageBox.Show(Application.Current.MainWindow,
            $"删除「{deck.Name}」及该词库的复习进度？此操作无法撤销。",
            "删除词库", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        return choice == MessageBoxResult.Yes
            ? RunDeckActionAsync(() => _host.Connection.DeleteDeckAsync(new DeckDeleteRequest { DeckId = deck.Id }))
            : Task.CompletedTask;
    }

    private async Task RunDeckActionAsync(Func<Task<SimpleResultDto>> action)
    {
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        IsBusy = true;
        try
        {
            var result = await action().ConfigureAwait(true);
            StatusMessage = result.Ok ? result.Message : string.Empty;
            ErrorMessage = result.Ok ? string.Empty : result.Message;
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

    private void PickFile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择词表",
            Filter = "词表文件|*.csv;*.txt;*.json|所有文件|*.*",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog() == true)
        {
            PreviewFile(dialog.FileName);
        }
    }

    private void PreviewFile(string path)
    {
        try
        {
            _fileText = null;
            ErrorMessage = string.Empty;
            StatusMessage = string.Empty;
            PreviewRows.Clear();
            PreviewHeader = "词条预览";
            CheckResult = string.Empty;

            var previousDefault = HasFile ? Path.GetFileNameWithoutExtension(FileName) : null;
            FileName = Path.GetFileName(path);
            HasFile = true;
            if (string.IsNullOrWhiteSpace(DeckName) || DeckName == previousDefault)
            {
                DeckName = Path.GetFileNameWithoutExtension(FileName);
            }

            var text = VocabImporter.ReadFileText(path);
            var preview = VocabImporter.ImportText(text, FileName);
            foreach (var card in preview.Cards.Take(3))
            {
                PreviewRows.Add($"{card.Word}  {card.Meaning}");
            }

            CheckResult = preview.Summary();
            if (preview.Issues.FirstOrDefault(issue => issue.IsError) is { } error)
            {
                ErrorMessage = error.ToString();
            }
            else if (preview.Cards.Count > 0)
            {
                _fileText = text;
            }
            else
            {
                ErrorMessage = "词表里没有词条。";
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = MainViewModel.Describe(ex);
        }
        finally
        {
            ImportCommand.NotifyCanExecuteChanged();
        }
    }

    private async Task ImportAsync()
    {
        if (_fileText is not { } text)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _host.Connection.ImportDeckAsync(new DeckImportRequest
            {
                DeckName = string.IsNullOrWhiteSpace(DeckName)
                    ? Path.GetFileNameWithoutExtension(FileName)
                    : DeckName.Trim(),
                FileName = FileName,
                CardsJson = text,
                ReplaceExisting = false,
            }).ConfigureAwait(true);

            StatusMessage = $"已导入「{result.Name}」，共 {result.CardCount} 张卡片。";
            ErrorMessage = string.Empty;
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
}

public sealed class DeckRow
{
    public string Id { get; init; } = string.Empty;

    public bool IsSelected { get; init; }

    public bool CanDelete { get; init; }

    public string SelectionLabel => IsSelected ? "已选择" : "选择词库";

    public string Name { get; init; } = string.Empty;

    public string CountText { get; init; } = string.Empty;

    public string DetailText { get; init; } = string.Empty;
}