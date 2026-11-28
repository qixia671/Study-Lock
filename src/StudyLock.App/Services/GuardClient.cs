using System.IO;
using System.IO.Pipes;
using System.Text;
using StudyLock.Core.Protocol;

namespace StudyLock.App.Services;

/// <summary>
/// 管道客户端。每次请求一行 JSON，服务回一行 JSON；连接断了自动重连一次。
/// 所有调用串行化，避免心跳和答题同时写管道把消息交错。
/// </summary>
public sealed class GuardClient : IGuardConnection
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _pipeName;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;

    public GuardClient(string? pipeName = null)
    {
        _pipeName = pipeName ?? ProtocolVersion.ServicePipe;
    }

    public bool EnforcesLock => true;

    public bool ServiceBacked => true;

    public string ModeName => "守卫服务";

    public async Task<string?> PingAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.Ping, null, cancellationToken).ConfigureAwait(false);
        if (!response.Ok)
        {
            return null;
        }

        var data = response.GetData<PingInfo>();
        return data?.Machine;
    }

    public async Task<BootstrapDto> BootstrapAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.Bootstrap, null, cancellationToken).ConfigureAwait(false);
        return Unwrap<BootstrapDto>(response) ?? throw new GuardClientException("守卫服务返回了空的启动状态。");
    }

    public async Task<SessionViewDto> StartSessionAsync(StartSessionRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.StartSession, request, cancellationToken).ConfigureAwait(false);
        return Unwrap<SessionViewDto>(response) ?? throw new GuardClientException("守卫服务没有返回会话数据。");
    }

    public async Task<AnswerResult> AnswerAsync(AnswerRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.SubmitAnswer, request, cancellationToken).ConfigureAwait(false);
        return Unwrap<AnswerResult>(response) ?? throw new GuardClientException("守卫服务没有返回答题结果。");
    }

    public async Task<HeartbeatResult> HeartbeatAsync(string sessionId, long clientMonotonicMs, int idleSeconds, CancellationToken cancellationToken = default)
    {
        var request = new HeartbeatRequest
        {
            SessionId = sessionId,
            ClientMonotonicMs = clientMonotonicMs,
            IdleSeconds = idleSeconds,
        };

        var response = await SendAsync(Actions.Heartbeat, request, cancellationToken).ConfigureAwait(false);
        return Unwrap<HeartbeatResult>(response) ?? throw new GuardClientException("守卫服务没有返回心跳结果。");
    }

    public async Task<SessionViewDto?> ViewAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.SessionView, null, cancellationToken).ConfigureAwait(false);
        if (!response.Ok && string.Equals(response.Code, "no_session", StringComparison.Ordinal))
        {
            return null;
        }

        return Unwrap<SessionViewDto>(response) ?? throw new GuardClientException("守卫服务没有返回会话视图。");
    }

    public async Task<AbandonStateDto> StartAbandonAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.StartAbandon, null, cancellationToken).ConfigureAwait(false);
        return Unwrap<AbandonStateDto>(response) ?? throw new GuardClientException("守卫服务没有返回放弃流程状态。");
    }

    public async Task<AbandonStateDto> CancelAbandonAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.CancelAbandon, null, cancellationToken).ConfigureAwait(false);
        return Unwrap<AbandonStateDto>(response) ?? throw new GuardClientException("守卫服务没有返回放弃流程状态。");
    }

    public async Task<AbandonStateDto> AbandonStateAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.AbandonState, null, cancellationToken).ConfigureAwait(false);
        return Unwrap<AbandonStateDto>(response) ?? throw new GuardClientException("守卫服务没有返回放弃流程状态。");
    }

    public Task<SimpleResultDto> ConfirmAbandonAsync(string reason, CancellationToken cancellationToken = default)
    {
        return ConfirmAbandonCoreAsync(reason, cancellationToken);
    }

    private async Task<SimpleResultDto> ConfirmAbandonCoreAsync(string reason, CancellationToken cancellationToken)
    {
        var response = await SendAsync(Actions.ConfirmAbandon, new AbandonRequest { Reason = reason }, cancellationToken).ConfigureAwait(false);
        return Unwrap<SimpleResultDto>(response) ?? throw new GuardClientException("守卫服务没有返回放弃结果。");
    }

    public async Task<StatsDto> StatsAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.Stats, null, cancellationToken).ConfigureAwait(false);
        return Unwrap<StatsDto>(response) ?? throw new GuardClientException("守卫服务没有返回统计数据。");
    }

    public async Task<List<DeckInfoDto>> DecksAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.Decks, null, cancellationToken).ConfigureAwait(false);
        return Unwrap<List<DeckInfoDto>>(response) ?? [];
    }

    public async Task<SimpleResultDto> SelectDeckAsync(DeckSelectionRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.DeckSelect, request, cancellationToken).ConfigureAwait(false);
        return Unwrap<SimpleResultDto>(response) ?? throw new GuardClientException("守卫服务没有返回选中词库的结果。");
    }

    public async Task<SimpleResultDto> DeleteDeckAsync(DeckDeleteRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.DeckDelete, request, cancellationToken).ConfigureAwait(false);
        return Unwrap<SimpleResultDto>(response) ?? throw new GuardClientException("守卫服务没有返回删除结果。");
    }

    public async Task<ScheduleDto> ScheduleAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.Schedule, null, cancellationToken).ConfigureAwait(false);
        return Unwrap<ScheduleDto>(response) ?? new ScheduleDto();
    }

    public async Task<ScheduleDto> SetScheduleAsync(SetScheduleRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.SetScheduleUser, request, cancellationToken).ConfigureAwait(false);
        return Unwrap<ScheduleDto>(response) ?? new ScheduleDto();
    }

    public async Task<LearningSettingsDto> SetLearningSettingsAsync(LearningSettingsDto request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.LearningSettings, request, cancellationToken).ConfigureAwait(false);
        return Unwrap<LearningSettingsDto>(response) ?? new LearningSettingsDto();
    }
    public async Task<TestStateDto> TestStateAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.TestState, null, cancellationToken).ConfigureAwait(false);
        return Unwrap<TestStateDto>(response) ?? new TestStateDto();
    }

    public async Task<TestStateDto> StartTestAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.TestStart, new TestStartRequest { SessionId = sessionId }, cancellationToken).ConfigureAwait(false);
        return Unwrap<TestStateDto>(response) ?? throw new GuardClientException("守卫服务没有返回测试题。");
    }

    public async Task<TestAnswerResult> AnswerTestAsync(TestAnswerRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.TestAnswer, request, cancellationToken).ConfigureAwait(false);
        return Unwrap<TestAnswerResult>(response) ?? throw new GuardClientException("守卫服务没有返回测试结果。");
    }

    public async Task<DeckInfoDto> ImportDeckAsync(DeckImportRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.DeckImport, request, cancellationToken).ConfigureAwait(false);
        return Unwrap<DeckInfoDto>(response) ?? throw new GuardClientException("守卫服务没有返回导入结果。");
    }

    // ---- v4：强制模式 / 任务包 / 监督人 ----

    public async Task<InviteDto> CreateInvitationAsync(InviteRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.InviteCreate, request, cancellationToken).ConfigureAwait(false);
        return Unwrap<InviteDto>(response) ?? throw new GuardClientException("守卫服务没有返回邀请信息。");
    }

    public async Task<RegisterInviteResultDto> RegisterInvitationAsync(RegisterInviteRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.InviteRegister, request, cancellationToken).ConfigureAwait(false);
        return Unwrap<RegisterInviteResultDto>(response) ?? throw new GuardClientException("守卫服务没有返回登记结果。");
    }

    public async Task<TaskImportResultDto> ImportTaskAsync(TaskImportRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.TaskImport, request, cancellationToken).ConfigureAwait(false);
        return Unwrap<TaskImportResultDto>(response) ?? throw new GuardClientException("守卫服务没有返回任务包结果。");
    }

    public async Task<GoalDto> GoalTodayAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.GoalToday, null, cancellationToken).ConfigureAwait(false);
        return Unwrap<GoalDto>(response) ?? new GoalDto();
    }

    public async Task<GoalDto> SetSelfGoalAsync(SelfGoalRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.GoalSet, request, cancellationToken).ConfigureAwait(false);
        return Unwrap<GoalDto>(response) ?? new GoalDto();
    }

    public async Task<ForcedModeStatusDto> ForcedStatusAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.ForcedStatus, null, cancellationToken).ConfigureAwait(false);
        return Unwrap<ForcedModeStatusDto>(response) ?? new ForcedModeStatusDto();
    }

    public async Task<ForcedModePreviewDto> PreviewForcedModeAsync(ForcedModeEnableRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.ForcedPreview, request, cancellationToken).ConfigureAwait(false);
        return Unwrap<ForcedModePreviewDto>(response) ?? throw new GuardClientException("守卫服务没有返回锁定预览。");
    }

    public async Task<ForcedModeStatusDto> EnableForcedModeAsync(ForcedModeEnableRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.ForcedEnable, request, cancellationToken).ConfigureAwait(false);
        return Unwrap<ForcedModeStatusDto>(response) ?? new ForcedModeStatusDto();
    }

    public async Task<ForcedModeStatusDto> ExtendEndDateAsync(EndDateRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.ForcedEndDate, request, cancellationToken).ConfigureAwait(false);
        return Unwrap<ForcedModeStatusDto>(response) ?? new ForcedModeStatusDto();
    }

    public async Task<CloseChallengeDto> CreateCloseChallengeAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.CloseChallenge, null, cancellationToken).ConfigureAwait(false);
        return Unwrap<CloseChallengeDto>(response) ?? throw new GuardClientException("守卫服务没有返回解锁挑战码。");
    }

    public async Task<CloseResultDto> SubmitCloseResponseAsync(CloseSubmitRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.CloseSubmit, request, cancellationToken).ConfigureAwait(false);
        return Unwrap<CloseResultDto>(response) ?? throw new GuardClientException("守卫服务没有返回解锁结果。");
    }

    public async Task<UnlockTicketResultDto> UnlockWithTicketAsync(UnlockTicketRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.UnlockTicket, request, cancellationToken).ConfigureAwait(false);
        return Unwrap<UnlockTicketResultDto>(response) ?? throw new GuardClientException("守卫服务没有返回解锁结果。");
    }

    public async Task<RevokeKeyResultDto> RevokeKeyAsync(RevokeKeyRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(Actions.RevokeKey, request, cancellationToken).ConfigureAwait(false);
        return Unwrap<RevokeKeyResultDto>(response) ?? throw new GuardClientException("守卫服务没有返回解除结果。");
    }
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Reset();
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }

    private async Task<RpcResponse> SendAsync(string action, object? payload, CancellationToken cancellationToken)
    {
        var request = RpcRequest.Create(action, payload);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Exception? last = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(action == Actions.SubmitAnswer ? 15 : 10));

                    await _writer!.WriteLineAsync(JsonDefaults.Serialize(request)).ConfigureAwait(false);
                    var line = await _reader!.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                    if (line is null)
                    {
                        throw new IOException("守卫服务关闭了连接。");
                    }

                    return JsonDefaults.Deserialize<RpcResponse>(line)
                           ?? throw new IOException("守卫服务返回了无法解析的响应。");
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

            throw new GuardClientException("无法连接守卫服务：" + (last?.Message ?? "未知错误"));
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
        timeout.CancelAfter(TimeSpan.FromSeconds(3));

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

    private static T? Unwrap<T>(RpcResponse response) where T : class
    {
        if (!response.Ok)
        {
            throw new GuardClientException(response.Error ?? "守卫服务拒绝了请求。", response.Code);
        }

        return response.GetData<T>();
    }

    private sealed class PingInfo
    {
        public int Version { get; set; }

        public string? Service { get; set; }

        public string? DisplayName { get; set; }

        public string? Machine { get; set; }
    }
}

public sealed class GuardClientException : Exception
{
    public GuardClientException(string message, string? code = null) : base(message)
    {
        Code = code;
    }

    public string? Code { get; }
}