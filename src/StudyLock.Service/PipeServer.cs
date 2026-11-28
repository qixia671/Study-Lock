using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StudyLock.Core.Protocol;
using StudyLock.Engine.Guard;

namespace StudyLock.Service;

/// <summary>
/// 两条命名管道：
///   StudyLock.Guard.v1 —— 普通登录用户可连，只能做学习相关操作；
///   StudyLock.Admin.v1 —— 仅管理员可连，管理工具用它改配置、发布词库、裁决释放。
/// 每行一个 JSON（一问一答），避免二进制分帧的麻烦，也方便手工调试。
/// </summary>
public sealed class PipeServer : BackgroundService
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly GuardEngine _engine;
    private readonly ILogger<PipeServer> _logger;

    public PipeServer(GuardEngine engine, ILogger<PipeServer> logger)
    {
        _engine = engine;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("命名管道服务启动：{Guard} / {Admin}", ProtocolVersion.ServicePipe, ProtocolVersion.AdminPipe);

        var guard = AcceptLoopAsync(ProtocolVersion.ServicePipe, adminOnly: false, stoppingToken);
        var admin = AcceptLoopAsync(ProtocolVersion.AdminPipe, adminOnly: true, stoppingToken);
        await Task.WhenAll(guard, admin).ConfigureAwait(false);
    }

    private async Task AcceptLoopAsync(string pipeName, bool adminOnly, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = CreatePipe(pipeName, adminOnly);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "创建管道 {Pipe} 失败，2 秒后重试。", pipeName);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            try
            {
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                pipe.Dispose();
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "等待管道 {Pipe} 连接失败。", pipeName);
                pipe.Dispose();
                continue;
            }

            _ = ServeAsync(pipe, adminOnly, ct);
        }
    }

    private static NamedPipeServerStream CreatePipe(string pipeName, bool adminOnly)
    {
        var security = new PipeSecurity();
        var localSystem = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

        security.AddAccessRule(new PipeAccessRule(localSystem, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(administrators, PipeAccessRights.FullControl, AccessControlType.Allow));

        if (!adminOnly)
        {
            var users = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
            security.AddAccessRule(new PipeAccessRule(users, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        }

        // 禁止远程（SMB）访问：锁定逻辑只在本机生效，避免网络用户绕过交互会话。
        var network = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        security.AddAccessRule(new PipeAccessRule(network, PipeAccessRights.FullControl, AccessControlType.Deny));

        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.WriteThrough,
            inBufferSize: 0,
            outBufferSize: 0,
            pipeSecurity: security);
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, bool adminOnly, CancellationToken ct)
    {
        await Task.Yield();
        try
        {
            using var reader = new StreamReader(pipe, Utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 16 * 1024, leaveOpen: true);
            using var writer = new StreamWriter(pipe, Utf8, bufferSize: 16 * 1024, leaveOpen: true) { AutoFlush = true };

            if (adminOnly && !IsClientAdministrator(pipe))
            {
                _logger.LogWarning("拒绝非管理员的管理管道连接。");
                await writer.WriteLineAsync(JsonDefaults.Serialize(
                    RpcResponse.Fail("forbidden", "管理操作需要管理员权限，请以管理员身份运行管理工具。"))).ConfigureAwait(false);
                return;
            }

            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idle.CancelAfter(TimeSpan.FromMinutes(15));

            while (!idle.IsCancellationRequested && pipe.IsConnected)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (line is null)
                {
                    break;
                }

                idle.CancelAfter(TimeSpan.FromMinutes(15));

                if (line.Length == 0)
                {
                    continue;
                }

                RpcResponse response;
                if (!JsonDefaults.TryDeserialize<RpcRequest>(line, out var request) || request is null)
                {
                    response = RpcResponse.Fail("bad_request", "无法解析请求 JSON。");
                }
                else
                {
                    response = PipeDispatch.Handle(_engine, request, adminOnly, _logger);
                }

                try
                {
                    await writer.WriteLineAsync(JsonDefaults.Serialize(response)).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    break;
                }
            }
        }
        catch (IOException)
        {
            // 客户端提前断开，属于正常情况。
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "管道连接处理异常。");
        }
        finally
        {
            try
            {
                pipe.Dispose();
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>在客户端令牌的冒充上下文里判断是否属于本地管理员组。</summary>
    private static bool IsClientAdministrator(NamedPipeServerStream pipe)
    {
        var isAdmin = false;
        try
        {
            pipe.RunAsClient(() =>
            {
                using var identity = WindowsIdentity.GetCurrent();
                isAdmin = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            });
        }
        catch (Exception)
        {
            // 冒充失败时一律按非管理员处理，宁可拒绝管理操作。
            return false;
        }

        return isAdmin;
    }
}