using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StudyLock.Core.Config;
using StudyLock.Engine.Guard;

namespace StudyLock.Service;

/// <summary>
/// 引擎主循环：每 TickSeconds 调一次 GuardEngine.Tick()。
/// 计时、看门狗、超时、释放到期都靠这个循环推进，所以它不能长时间阻塞。
/// </summary>
public sealed class GuardWorker : BackgroundService
{
    private readonly GuardEngine _engine;
    private readonly GuardOptions _options;
    private readonly ILogger<GuardWorker> _logger;

    public GuardWorker(GuardEngine engine, GuardOptions options, ILogger<GuardWorker> logger)
    {
        _engine = engine;
        _options = options;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var period = TimeSpan.FromSeconds(Math.Max(1, _options.TickSeconds));
        _logger.LogInformation("守卫循环启动，周期 {Period} 秒。", period.TotalSeconds);

        using var timer = new PeriodicTimer(period);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                _engine.Tick();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "守卫循环执行失败，将在下一周期重试。");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                {
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        _logger.LogInformation("守卫循环已退出。");
    }
}