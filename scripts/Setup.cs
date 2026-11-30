using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("StudyLock 安装程序")]
[assembly: AssemblyProduct("StudyLock")]

internal static class Setup
{
    [STAThread]
    private static int Main()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        var exitCode = 1;
        using (var window = new Form())
        {
            window.Text = "StudyLock 安装程序";
            window.ClientSize = new Size(512, 166);
            window.StartPosition = FormStartPosition.CenterScreen;
            window.FormBorderStyle = FormBorderStyle.FixedDialog;
            window.MinimizeBox = false;
            window.MaximizeBox = false;
            window.AutoScaleMode = AutoScaleMode.Font;
            var currentDirectory = GetInstallDirectory();
            window.Controls.Add(new Label
            {
                Text = "选择背词锁的安装文件夹",
                AutoSize = true,
                Location = new Point(16, 16)
            });
            var directory = new TextBox { Text = currentDirectory, Location = new Point(16, 42), Width = 385 };
            var browse = new Button { Text = "浏览…", Location = new Point(411, 40), Size = new Size(85, 27) };
            var install = new Button { Text = "安装", Location = new Point(320, 121), Size = new Size(82, 30) };
            var cancel = new Button { Text = "取消", Location = new Point(414, 121), Size = new Size(82, 30) };
            var status = new Label
            {
                Text = "请选择本机 NTFS 磁盘上的独立文件夹，例如 D:\\StudyLock。",
                AutoSize = true,
                Location = new Point(16, 78)
            };
            var progress = new ProgressBar
            {
                Location = new Point(16, 121), Size = new Size(282, 21),
                Style = ProgressBarStyle.Marquee, Visible = false
            };
            window.Controls.AddRange(new Control[] { directory, browse, install, cancel, status, progress });
            window.AcceptButton = install;
            window.CancelButton = cancel;
            window.ActiveControl = install;
            var installing = false;
            window.FormClosing += delegate(object sender, FormClosingEventArgs e) { e.Cancel = installing; };
            cancel.Click += delegate { window.Close(); };
            browse.Click += delegate
            {
                using (var picker = new FolderBrowserDialog())
                {
                    picker.Description = "选择安装位置。会在所选位置下使用 StudyLock 文件夹。";
                    picker.ShowNewFolderButton = false;
                    if (Directory.Exists(directory.Text))
                    {
                        picker.SelectedPath = directory.Text;
                    }
                    if (picker.ShowDialog(window) == DialogResult.OK)
                    {
                        var selected = picker.SelectedPath.TrimEnd(Path.DirectorySeparatorChar);
                        directory.Text = string.Equals(selected, currentDirectory, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(Path.GetFileName(selected), "StudyLock", StringComparison.OrdinalIgnoreCase)
                            ? selected : Path.Combine(picker.SelectedPath, "StudyLock");
                    }
                }
            };
            install.Click += async delegate
            {
                installing = true;
                directory.Enabled = browse.Enabled = install.Enabled = cancel.Enabled = false;
                status.Text = "正在安装背词锁和守卫服务…";
                progress.Visible = true;
                try
                {
                    var destination = NormalizeInstallDirectory(directory.Text);
                    await Task.Run(() =>
                    {
                        using (var mutex = new Mutex(false, @"Global\StudyLock.Setup"))
                        {
                            try
                            {
                                if (!mutex.WaitOne(0))
                                {
                                    throw new InvalidOperationException("另一个背词锁安装程序正在运行。");
                                }
                            }
                            catch (AbandonedMutexException) { }
                            try { Install(destination); }
                            finally { mutex.ReleaseMutex(); }
                        }
                    });
                    exitCode = 0;
                    MessageBox.Show(window, "守卫服务已启动，并设为开机自动运行。\n安装位置：" + destination
                        + "\n可以从开始菜单打开 StudyLock。",
                        window.Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    installing = false;
                    window.Close();
                }
                catch (Exception error)
                {
                    MessageBox.Show(window, error.Message, "StudyLock 安装失败",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                    installing = false;
                    directory.Enabled = browse.Enabled = install.Enabled = cancel.Enabled = true;
                    status.Text = "请检查安装文件夹后重试。";
                    progress.Visible = false;
                }
            };
            Application.Run(window);
        }
        return exitCode;
    }

    private static string GetInstallDirectory()
    {
        var imagePath = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\StudyLockGuard", "ImagePath", null) as string;
        if (!string.IsNullOrWhiteSpace(imagePath))
        {
            imagePath = imagePath.Trim().Trim('"');
            if (string.Equals(Path.GetFileName(imagePath), "StudyLock.Service.exe", StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetDirectoryName(imagePath);
            }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "StudyLock");
    }

    private static string NormalizeInstallDirectory(string text)
    {
        var value = text.Trim().Replace('/', '\\');
        if (value.Length < 4 || value[1] != ':' || value[2] != '\\' || value.IndexOf(':', 2) >= 0)
        {
            throw new ArgumentException("请输入本机磁盘上的完整文件夹路径，例如 D:\\StudyLock。");
        }
        var fullPath = Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar);
        if (fullPath.Length <= 2)
        {
            throw new ArgumentException("请选择磁盘下的独立文件夹。");
        }
        return fullPath;
    }

    private static void Install(string destination)
    {
        // 在受保护的 Program Files 中暂存要以管理员身份执行的脚本。
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var stage = Path.Combine(programFiles, "StudyLock.Setup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            ExtractPayload(stage);
            var shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            var installer = Path.Combine(stage, @"scripts\install.ps1");
            var options = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + installer
                + "\" -SourceDir \"" + stage + "\" -InstallDir \"" + destination + "\"";
            var outputEncoding = System.Text.Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
            using (var process = Process.Start(new ProcessStartInfo(shell, options)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = outputEncoding,
                StandardErrorEncoding = outputEncoding
            }))
            {
                var output = process.StandardOutput.ReadToEndAsync();
                var errors = process.StandardError.ReadToEndAsync();
                process.WaitForExit();
                var details = errors.GetAwaiter().GetResult().Trim();
                var status = output.GetAwaiter().GetResult().Trim();
                if (process.ExitCode != 0)
                {
                    var message = details.Length > 0 ? details : status;
                    if (message.Length > 1000)
                    {
                        message = message.Substring(message.Length - 1000);
                    }
                    throw new InvalidOperationException(message.Length > 0 ? message : "安装失败，请重试。");
                }
            }
        }
        finally
        {
            try
            {
                Directory.Delete(stage, true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void ExtractPayload(string destination)
    {
        using (var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("StudyLock.Payload.zip"))
        {
            if (payload == null) throw new InvalidDataException("安装包缺少程序文件。");
            using (var archive = new ZipArchive(payload, ZipArchiveMode.Read))
            {
                archive.ExtractToDirectory(destination);
            }
        }
    }
}
