using System.IO;

namespace StudyLock.App.Services;

/// <summary>
/// 启动时二选一：优先连已安装的守卫服务（有看门狗与数据目录 ACL）；
/// 连不上就退回进程内的「本机守护」。两者规则一致，只是保护强度不同。
/// 连接判定用 ping + 2 秒超时，避免服务卡死时界面一直白屏。
/// </summary>
public static class GuardConnectionFactory
{
    public static async Task<IGuardConnection> ConnectAsync(CancellationToken cancellationToken = default)
    {
        var client = new GuardClient();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            await client.PingAsync(cts.Token).ConfigureAwait(false);
            return client;
        }
        catch (OperationCanceledException)
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (IOException)
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }

        return EmbeddedGuard.Create();
    }
}