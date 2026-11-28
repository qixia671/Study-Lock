using System.IO;
using System.IO.Pipes;
using System.Text;
using StudyLock.Core.Protocol;

namespace StudyLock.Admin;

/// <summary>
/// 管理工具侧的管道客户端。只连管理员管道（StudyLock.Admin.v1），
/// 服务端会在 accept 后检查客户端是否真的提权，未提权直接拒绝。
/// </summary>
internal sealed class AdminClient : IDisposable
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _pipeName;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;

    public AdminClient(string? pipeName = null)
    {
        _pipeName = pipeName ?? ProtocolVersion.AdminPipe;
    }

    public async Task<T> CallAsync<T>(string action, object? payload, CancellationToken cancellationToken = default)
        where T : class
    {
        var response = await SendAsync(action, payload, cancellationToken).ConfigureAwait(false);
        if (!response.Ok)
        {
            throw new AdminException(response.Error ?? "服务拒绝了请求。", response.Code);
        }

        return response.GetData<T>() ?? throw new AdminException("服务返回了空的响应数据。");
    }

    public async Task<RpcResponse> SendAsync(string action, object? payload, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var request = RpcRequest.Create(action, payload);
            Exception? last = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(20));

                    await _writer!.WriteLineAsync(JsonDefaults.Serialize(request)).ConfigureAwait(false);
                    var line = await _reader!.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                    if (line is null)
                    {
                        throw new IOException("服务关闭了管道连接。");
                    }

                    return JsonDefaults.Deserialize<RpcResponse>(line)
                           ?? throw new IOException("无法解析服务返回的 JSON。");
                }
                catch (UnauthorizedAccessException)
                {
                    throw new AdminException("管理管道拒绝访问：请用管理员身份运行本工具。", "access_denied");
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException)
                {
                    last = ex;
                    Reset();
                    if (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                }
            }

            throw new AdminException("无法连接守卫服务：" + (last?.Message ?? "未知错误"), "not_connected");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EnsureConnectedAsync(CancellationToken cancellationToken)
    {
        if (_pipe is { IsConnected: true } && _reader is not null && _writer is not null)
        {
            return;
        }

        Reset();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));

        var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
        }
        catch
        {
            pipe.Dispose();
            throw;
        }

        _pipe = pipe;
        _reader = new StreamReader(pipe, Utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 16 * 1024, leaveOpen: true);
        _writer = new StreamWriter(pipe, Utf8, bufferSize: 16 * 1024, leaveOpen: true) { AutoFlush = true };
    }

    private void Reset()
    {
        try
        {
            _reader?.Dispose();
            _writer?.Dispose();
            _pipe?.Dispose();
        }
        catch (IOException)
        {
        }
        finally
        {
            _reader = null;
            _writer = null;
            _pipe = null;
        }
    }

    public void Dispose()
    {
        Reset();
        _gate.Dispose();
    }
}

internal sealed class AdminException : Exception
{
    public AdminException(string message, string? code = null) : base(message)
    {
        Code = code;
    }

    public string? Code { get; }
}