using System.Text.Json;
using Microsoft.Extensions.Logging;
using StudyLock.Core.Protocol;
using StudyLock.Engine.Guard;

namespace StudyLock.Service;

/// <summary>
/// 把管道请求分派到 GuardEngine。这里只做协议解析和权限边界，业务判断全在引擎里。
/// 返回的数据都是 DTO，序列化统一走 JsonDefaults，保证界面端能一致地反序列化。
/// </summary>
internal static class PipeDispatch
{
    public static RpcResponse Handle(GuardEngine engine, RpcRequest request, bool adminConnection, ILogger logger)
    {
        try
        {
            if (request.Version != ProtocolVersion.Current)
            {
                return RpcResponse.Fail("bad_version", $"协议版本不一致：服务端 {ProtocolVersion.Current}，客户端 {request.Version}。请重新安装客户端。");
            }

            var action = request.Action?.Trim() ?? string.Empty;
            if (action.Length == 0)
            {
                return RpcResponse.Fail("bad_request", "缺少 action。");
            }

            if (action.StartsWith("admin.", StringComparison.Ordinal) && !adminConnection)
            {
                return RpcResponse.Fail("forbidden", "该操作只能通过管理工具（管理员权限）执行。");
            }

            switch (action)
            {
                case Actions.Ping:
                    return RpcResponse.Success(new
                    {
                        version = ProtocolVersion.Current,
                        service = ProtocolVersion.ServiceName,
                        displayName = ProtocolVersion.DisplayName,
                        utc = DateTimeOffset.UtcNow,
                        machine = Environment.MachineName,
                    });

                case Actions.Bootstrap:
                    return RpcResponse.Success(engine.Bootstrap());

                case Actions.StartSession:
                    return RpcResponse.Success(engine.StartSession(Payload<StartSessionRequest>(request)));

                case Actions.SubmitAnswer:
                    return RpcResponse.Success(engine.Answer(Payload<AnswerRequest>(request)));

                case Actions.DeckSelect:
                    return RpcResponse.Success(engine.SelectDeck(Payload<DeckSelectionRequest>(request)));

                case Actions.DeckDelete:
                    return RpcResponse.Success(engine.DeleteDeck(Payload<DeckDeleteRequest>(request)));

                case Actions.DeckImport:
                    return RpcResponse.Success(engine.ImportDeck(Payload<DeckImportRequest>(request)));

                case Actions.TestState:
                    return RpcResponse.Success(engine.TestState());

                case Actions.TestStart:
                    return RpcResponse.Success(engine.StartTest(Payload<TestStartRequest>(request)));

                case Actions.TestAnswer:
                    return RpcResponse.Success(engine.AnswerTest(Payload<TestAnswerRequest>(request)));

                case Actions.Heartbeat:
                    return RpcResponse.Success(engine.Heartbeat(Payload<HeartbeatRequest>(request)));

                case Actions.SessionView:
                    return RpcResponse.Success(engine.View());

                case Actions.StartAbandon:
                    return RpcResponse.Success(engine.StartAbandon());

                case Actions.CancelAbandon:
                    return RpcResponse.Success(engine.CancelAbandon());

                case Actions.AbandonState:
                    return RpcResponse.Success(engine.AbandonState());

                case Actions.ConfirmAbandon:
                    return RpcResponse.Success(engine.ConfirmAbandon(Payload<AbandonRequest>(request)));

                case Actions.RequestRelease:
                    return RpcResponse.Success(engine.RequestRelease(Payload<ReleaseRequestDto>(request)));


                case Actions.Stats:
                    return RpcResponse.Success(engine.Stats());

                case Actions.Decks:
                    return RpcResponse.Success(engine.Decks());

                case Actions.Schedule:
                    return RpcResponse.Success(engine.Schedule());

                case Actions.SetScheduleUser:
                    return RpcResponse.Success(engine.SetScheduleByUser(Payload<SetScheduleRequest>(request)));

                case Actions.LearningSettings:
                    return RpcResponse.Success(engine.SetLearningSettings(Payload<LearningSettingsDto>(request)));

                // ---- v4：强制模式 / 任务包 / 监督人 ----
                case Actions.InviteCreate:
                    return RpcResponse.Success(engine.CreateInvitation(Payload<InviteRequest>(request)));

                case Actions.InviteRegister:
                    return RpcResponse.Success(engine.RegisterInvitation(Payload<RegisterInviteRequest>(request)));

                case Actions.TaskImport:
                    return RpcResponse.Success(engine.ImportTask(Payload<TaskImportRequest>(request)));

                case Actions.GoalToday:
                    return RpcResponse.Success(engine.GoalToday());

                case Actions.GoalSet:
                    return RpcResponse.Success(engine.SetSelfGoal(Payload<SelfGoalRequest>(request)));

                case Actions.ForcedStatus:
                    return RpcResponse.Success(engine.ForcedStatus());

                case Actions.ForcedPreview:
                    return RpcResponse.Success(engine.PreviewForcedMode(Payload<ForcedModeEnableRequest>(request)));

                case Actions.ForcedEnable:
                    return RpcResponse.Success(engine.EnableForcedMode(Payload<ForcedModeEnableRequest>(request)));

                case Actions.ForcedEndDate:
                    return RpcResponse.Success(engine.ExtendEndDate(Payload<EndDateRequest>(request)));

                case Actions.CloseChallenge:
                    return RpcResponse.Success(engine.CreateCloseChallenge());

                case Actions.CloseSubmit:
                    return RpcResponse.Success(engine.SubmitCloseResponse(Payload<CloseSubmitRequest>(request)));

                case Actions.UnlockTicket:
                    return RpcResponse.Success(engine.UnlockWithTicket(Payload<UnlockTicketRequest>(request)));

                case Actions.RevokeKey:
                    return RpcResponse.Success(engine.RevokeKey(Payload<RevokeKeyRequest>(request)));

                case Actions.AppReady:
                    engine.MarkAppReady(Payload<AppReadyDto>(request));
                    return RpcResponse.Success(new SimpleResultDto { Ok = true, Message = "已登记界面就绪。" });

                case Actions.AppClosing:
                    engine.MarkAppClosing(ReadString(request.Data));
                    return RpcResponse.Success(new SimpleResultDto { Ok = true, Message = "已登记界面退出。" });

                case Actions.AdminStatus:
                    return RpcResponse.Success(engine.Status());

                case Actions.AdminMaintenance:
                    return RpcResponse.Success(engine.SetMaintenance(Payload<MaintenanceRequest>(request)));

                case Actions.AdminPublish:
                    return RpcResponse.Success(engine.Publish(Payload<PublishRequest>(request)));

                case Actions.AdminSetSchedule:
                    return RpcResponse.Success(engine.SetSchedule(Payload<SetScheduleRequest>(request)));

                case Actions.AdminSetConfig:
                    return RpcResponse.Success(engine.SetConfig(Payload<SetConfigRequest>(request)));

                case Actions.AdminSetLock:
                    return RpcResponse.Success(engine.SetLockArmed(PayloadOrNew<LockAdminRequest>(request)));

                case Actions.AdminReleaseInfo:
                    return RpcResponse.Success(engine.ReleaseInfo());

                case Actions.AdminClearRelease:
                    return RpcResponse.Success(engine.ClearRelease(PayloadOrNew<ReleaseDecisionRequest>(request)));

                case Actions.AdminApproveRelease:
                    return RpcResponse.Success(engine.ApproveRelease(PayloadOrNew<ReleaseDecisionRequest>(request)));

                case Actions.AdminRejectRelease:
                    return RpcResponse.Success(engine.RejectRelease(PayloadOrNew<ReleaseDecisionRequest>(request)));

                default:
                    return RpcResponse.Fail("unknown_action", $"未知操作：{action}");
            }
        }
        catch (GuardException ex)
        {
            return RpcResponse.Fail(ex.Code, ex.Message);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "请求数据无法解析：{Action}", request.Action);
            return RpcResponse.Fail("bad_request", "请求数据格式不正确。");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "处理管道请求失败：{Action}", request.Action);
            return RpcResponse.Fail("internal", "服务端处理失败：" + ex.Message);
        }
    }

    private static T Payload<T>(RpcRequest request) where T : class, new()
        => PayloadOrNew<T>(request);

    private static T PayloadOrNew<T>(RpcRequest request) where T : class, new()
    {
        if (request.Data is null || request.Data.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return new T();
        }

        return JsonDefaults.DeserializeElement<T>(request.Data)
               ?? throw new GuardException("bad_request", "请求数据为空或格式不正确。");
    }

    private static string? ReadString(JsonElement? data)
    {
        if (data is null || data.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        return data.Value.ValueKind == JsonValueKind.String ? data.Value.GetString() : data.Value.GetRawText();
    }
}