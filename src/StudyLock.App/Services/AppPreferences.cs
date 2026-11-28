using System.IO;
using System.Text.Json;
using StudyLock.Core.Config;
using StudyLock.Core.Protocol;

namespace StudyLock.App.Services;

internal sealed record AppPreferences
{
    private static string FilePath
    {
        get
        {
            var root = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryOverrideVariable);
            if (string.IsNullOrWhiteSpace(root))
            {
                root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StudyLock");
            }

            return Path.Combine(root, "ui-settings.json");
        }
    }

    public bool ShowPhonetic { get; init; } = true;

    public bool ShowExamples { get; init; } = true;

    public int SpeechRate { get; init; }

    public static AppPreferences Load()
    {
        try
        {
            if (File.Exists(FilePath) && JsonDefaults.Deserialize<AppPreferences>(File.ReadAllText(FilePath)) is { } settings)
            {
                return settings with { SpeechRate = Math.Clamp(settings.SpeechRate, -3, 3) };
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 损坏或不可读的偏好文件使用默认值。
        }

        return new AppPreferences();
    }

    public void Save()
    {
        var file = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temporary = file + ".tmp";
        File.WriteAllText(temporary, JsonDefaults.Serialize(this));
        File.Move(temporary, file, overwrite: true);
    }
}
