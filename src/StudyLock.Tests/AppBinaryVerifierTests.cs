using StudyLock.Engine.Guard;

namespace StudyLock.Tests;

/// <summary>
/// 界面哈希清单校验：服务在看门狗拉起界面前跑的就是这套逻辑，
/// 这里用临时目录造 exe/dll 验证"缺失、篡改、老格式"三种情况。
/// </summary>
public sealed class AppBinaryVerifierTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "studylock-hash", Guid.NewGuid().ToString("N"));

    public AppBinaryVerifierTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响结论。
        }
    }

    [Fact]
    public void MissingManifestMeansVerificationDisabled()
    {
        var exe = MakeFile("StudyLock.App.exe", "exe-bytes");

        Assert.True(AppBinaryVerifier.Verify(exe, out var error));
        Assert.Null(error);
    }

    [Fact]
    public void MatchingManifestCoversExeAndDll()
    {
        var (exe, dll) = MakeAppFiles();
        WriteManifest(exe, (exe, "StudyLock.App.exe"), (dll, "StudyLock.App.dll"));

        Assert.True(AppBinaryVerifier.Verify(exe, out var error));
        Assert.Null(error);
    }

    [Fact]
    public void ReplacedDllIsRejected()
    {
        var (exe, dll) = MakeAppFiles();
        WriteManifest(exe, (exe, "StudyLock.App.exe"), (dll, "StudyLock.App.dll"));

        File.WriteAllText(dll, "tampered-dll");

        Assert.False(AppBinaryVerifier.Verify(exe, out var error));
        Assert.NotNull(error);
        Assert.Contains("哈希", error);
        Assert.Contains("StudyLock.App.dll", error);
    }

    [Fact]
    public void ManifestEntryForMissingFileIsRejected()
    {
        var exe = MakeFile("StudyLock.App.exe", "exe-bytes");
        File.WriteAllText(
            AppBinaryVerifier.ManifestPath(exe),
            AppBinaryVerifier.FormatLine(AppBinaryVerifier.ComputeHash(exe), "StudyLock.App.exe") + Environment.NewLine
            + AppBinaryVerifier.FormatLine(new string('a', 64), "ghost.dll") + Environment.NewLine);

        Assert.False(AppBinaryVerifier.Verify(exe, out var error));
        Assert.Contains("哈希", error);
        Assert.Contains("ghost.dll", error);
    }

    [Fact]
    public void LegacySingleHashLineChecksTheExe()
    {
        var exe = MakeFile("StudyLock.App.exe", "legacy-exe");
        var manifest = AppBinaryVerifier.ManifestPath(exe);
        File.WriteAllText(manifest, AppBinaryVerifier.ComputeHash(exe).ToUpperInvariant());

        Assert.True(AppBinaryVerifier.Verify(exe, out _));

        File.WriteAllText(exe, "replaced-exe");
        Assert.False(AppBinaryVerifier.Verify(exe, out var error));
        Assert.Contains("哈希", error);
    }

    [Fact]
    public void MalformedManifestIsRejected()
    {
        var exe = MakeFile("StudyLock.App.exe", "exe-bytes");
        File.WriteAllText(AppBinaryVerifier.ManifestPath(exe), "not-a-sha256  StudyLock.App.exe");

        Assert.False(AppBinaryVerifier.Verify(exe, out var error));
        Assert.Contains("格式", error);
    }

    private (string Exe, string Dll) MakeAppFiles()
    {
        var exe = MakeFile("StudyLock.App.exe", "exe-bytes");
        var dll = MakeFile("StudyLock.App.dll", "dll-bytes");
        return (exe, dll);
    }

    private string MakeFile(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private void WriteManifest(string exe, params (string Path, string Name)[] entries)
    {
        var text = AppBinaryVerifier.BuildManifest(
            entries.Select(e => (AppBinaryVerifier.ComputeHash(e.Path), e.Name)));
        File.WriteAllText(AppBinaryVerifier.ManifestPath(exe), text);
    }
}