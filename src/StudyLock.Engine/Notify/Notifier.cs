using System.Net;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using StudyLock.Core.Config;

namespace StudyLock.Engine.Notify;

public enum NotificationLevel
{
    Info = 0,
    Warning = 1,
    Critical = 2,
}

public sealed record GuardNotification(
    string Title,
    string Body,
    NotificationLevel Level = NotificationLevel.Info,
    string? DedupKey = null,
    IReadOnlyDictionary<string, string>? Data = null)
{
    public string ToPlainText()
    {
        var head = Level switch
        {
            NotificationLevel.Critical => "【严重】",
            NotificationLevel.Warning => "【提醒】",
            _ => string.Empty,
        };
        return $"{head}{Title}\n{Body}";
    }
}

public interface INotifier
{
    string Name { get; }

    Task SendAsync(GuardNotification notification, CancellationToken cancellationToken = default);
}

public sealed class NullNotifier : INotifier
{
    public string Name => "null";

    public Task SendAsync(GuardNotification notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>把通知追加到 logs/notifications.jsonl，方便事后追查"到底通知没通知搭子"。</summary>
public sealed class FileNotifier : INotifier
{
    private readonly string _path;

    private readonly object _gate = new();

    public FileNotifier(string path)
    {
        _path = path;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }

    public string Name => "file";

    public Task SendAsync(GuardNotification notification, CancellationToken cancellationToken = default)
    {
        var line = JsonSerializer.Serialize(new
        {
            at = DateTimeOffset.UtcNow.ToString("O"),
            level = notification.Level.ToString(),
            title = notification.Title,
            body = notification.Body,
            data = notification.Data,
        });

        lock (_gate)
        {
            File.AppendAllText(_path, line + Environment.NewLine, Encoding.UTF8);
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// 企业微信 / 钉钉 / Server 酱 等群机器人 webhook。
/// 请求体用两家机器人通用的 text 格式。
/// </summary>
public sealed class WebhookNotifier : INotifier, IDisposable
{
    private readonly HttpClient _http;

    private readonly string _url;

    public WebhookNotifier(string url, HttpClient? http = null)
    {
        _url = url;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
    }

    public string Name => "webhook";

    public async Task SendAsync(GuardNotification notification, CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Serialize(new
        {
            msgtype = "text",
            text = new { content = notification.ToPlainText() },
        });

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync(_url, content, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public void Dispose() => _http.Dispose();
}

public sealed class SmtpNotifier : INotifier
{
    private readonly string _host;

    private readonly int _port;

    private readonly bool _useSsl;

    private readonly string? _user;

    private readonly string? _password;

    private readonly string _from;

    private readonly string _to;

    public SmtpNotifier(string host, int port, bool useSsl, string? user, string? password, string from, string to)
    {
        _host = host;
        _port = port;
        _useSsl = useSsl;
        _user = user;
        _password = password;
        _from = from;
        _to = to;
    }

    public string Name => "smtp";

    public async Task SendAsync(GuardNotification notification, CancellationToken cancellationToken = default)
    {
        using var message = new MailMessage(_from, _to)
        {
            Subject = "[StudyLock] " + notification.Title,
            Body = notification.ToPlainText(),
            BodyEncoding = Encoding.UTF8,
            SubjectEncoding = Encoding.UTF8,
        };

        using var client = new SmtpClient(_host, _port) { EnableSsl = _useSsl };
        if (!string.IsNullOrEmpty(_user))
        {
            client.Credentials = new NetworkCredential(_user, _password);
        }

        await client.SendMailAsync(message, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>多个渠道一起发；单个渠道失败不影响其他渠道。</summary>
public sealed class CompositeNotifier : INotifier
{
    private readonly IReadOnlyList<INotifier> _channels;

    private readonly Action<string, Exception>? _onError;

    public CompositeNotifier(IEnumerable<INotifier> channels, Action<string, Exception>? onError = null)
    {
        _channels = channels.ToList();
        _onError = onError;
    }

    public string Name => "composite";

    public async Task SendAsync(GuardNotification notification, CancellationToken cancellationToken = default)
    {
        foreach (var channel in _channels)
        {
            try
            {
                await channel.SendAsync(notification, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _onError?.Invoke(channel.Name, ex);
            }
        }
    }

    /// <summary>按配置组装通知渠道：文件日志永远有，webhook / SMTP 配了才加。</summary>
    public static CompositeNotifier FromOptions(GuardOptions options, AppPaths paths, Action<string, Exception>? onError = null)
    {
        var channels = new List<INotifier> { new FileNotifier(Path.Combine(paths.LogsDirectory, "notifications.jsonl")) };
        if (!string.IsNullOrWhiteSpace(options.WebhookUrl))
        {
            channels.Add(new WebhookNotifier(options.WebhookUrl!));
        }

        if (!string.IsNullOrWhiteSpace(options.SmtpHost)
            && !string.IsNullOrWhiteSpace(options.SmtpFrom)
            && !string.IsNullOrWhiteSpace(options.SmtpTo))
        {
            channels.Add(new SmtpNotifier(
                options.SmtpHost!,
                options.SmtpPort,
                options.SmtpUseSsl,
                options.SmtpUser,
                options.SmtpPassword,
                options.SmtpFrom!,
                options.SmtpTo!));
        }

        return new CompositeNotifier(channels, onError);
    }
}