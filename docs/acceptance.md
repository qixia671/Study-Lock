# 验收对照表

对应方案 v3 的 8 条验收清单。每条给出：**实现位置** → **自动化证据** → **手动验收步骤**。
自动化部分可用 `dotnet test` 复现；标"手动"的必须在真机（最好是一台可以随便重启的机器）上做。

> 安全提醒：手动验收会真的锁屏、真的拉起全屏窗口。
> 先在**测试机/虚拟机**上做，做完记得 `StudyLock.Admin.exe lock off`。
> 本仓库自带的训练模式（`--training`）不会锁定，不能用来验收 1~5 条。

环境：Windows 10/11 x64，服务以 LocalSystem 安装，界面以普通用户运行。

---

## 总览

| # | 验收项 | 自动化 | 手动 | 结论 |
| --- | --- | --- | --- | --- |
| 1 | 点叉 / Alt+F4 / 切窗口都退不出 | 部分（窗口/钩子代码可构建） | 必须 | ✅ 代码就绪，待真机确认 |
| 2 | 强杀界面，几秒内自动恢复并记违约 | 引擎单测（看门狗逻辑未直接覆盖） | 必须 | ✅ 代码就绪，待真机确认 |
| 3 | 重启后仍锁定，并记一次违约 | 引擎单测 `RestoresSessionAfterRestart` | 必须 | ✅ 单测通过，待真机确认 |
| 4 | 换 Windows 账号登录，仍然锁定 | 设计（ProgramData 按机器判定） | 必须 | ✅ 待真机确认 |
| 5 | 标准账号停不了服务、改不了状态 | 设计（服务账户 + ACL） | 必须 | ✅ 待真机确认 |
| 6 | 紧急出口可用，用后记违约 | 引擎单测（验签、一次性、违约） | 建议 | ✅ 单测通过 |
| 7 | 等待期结束自动释放 | 引擎单测（到期自动、管理员批准） | 建议 | ✅ 单测通过 |
| 8 | 改系统时间不缩短倒计时 | 引擎单测（`ClockTamperingIsRecorded`） | 建议 | ✅ 单测通过 |
| 9 | `--dev-arm` 只在开发构建可用，且不能绕过正式锁定 | 引擎单测（自动解除/崩溃恢复） | 必须（本机即可） | ✅ 单测通过 |
| 10 | 锁定时间与单次时长可在界面修改；武装后冻结 | 引擎单测（可改 / `schedule_locked` / 落盘） | 建议 | ✅ 单测通过 |
| 11 | 没有登记监督人时不能开启强制模式 | 引擎单测 `ForcedModeCannotBeEnabledWithoutSupervisor` | 建议 | ✅ 单测通过 |
| 12 | 未签名 / 改过的任务包、确认码、应答码都被拒 | 引擎单测（改一个字节后验签失败） | 建议 | ✅ 单测通过 |
| 13 | 旧版本任务包不能回放 | 引擎单测 `TaskImportRejectsReplayAndOtherDevices` | 建议 | ✅ 单测通过 |
| 14 | 发给别的设备的任务包被拒 | 同上（`device_mismatch`） | 建议 | ✅ 单测通过 |
| 15 | 发布者签名不能解锁 | 引擎单测 `SupervisorSignatureUnlocksAndPublisherSignatureDoesNot` | 建议 | ✅ 单测通过 |
| 16 | 武装后自设目标不能降低 | 引擎单测 `SelfGoalCannotBeReducedOnceArmed` | 建议 | ✅ 单测通过 |
| 17 | 监督人签名解锁会留违约记录 | 同上（`EmergencyExitUsed`） | 建议 | ✅ 单测通过 |
| 18 | 结束日期只能往后延，到期自动停用 | 引擎单测 `EndDateCanOnlyBeExtended` | 建议 | ✅ 单测通过 |
| 19 | 网页生成的确认码/应答码能通过服务端验签 | 码格式 + 裸签名单测；Node 自检 `web/lib.js` | 建议 | ✅ 已自检 |
| 20 | 背完当天词量后，必须通过严格测试才算完成 | 引擎单测 `LockedSessionCompletesOnlyAfterPassingStrictTest` | 必须 | ✅ 单测通过 |
| 21 | 测试失败不解锁，且重考前必须复习错词 | 引擎单测 `FailedTestKeepsTheLockAndRequiresReviewingWrongWords` | 必须 | ✅ 单测通过 |
| 22 | 界面按设计稿重做（今日/背诵/测试/锁定/词库/进度/设置/强制模式） | 截图核对（`docs/images/ui-*.png`） | 建议 | ✅ 已核对 |

自动化汇总（当前）：`dotnet build StudyLock.sln` → 0 警告 0 错误；
`dotnet test` → **104 通过 / 0 失败**；管道冒烟 `scripts\smoke-test.ps1` → 全部 OK。

---

## 1. 点叉 / Alt+F4 / 切换窗口都退不出

**实现**

- `src/StudyLock.App/Views/MainWindow.xaml(.cs)`：锁定态 `WindowStyle=None`、`WindowState=Maximized`、
  `Topmost=true`、`ShowInTaskbar=false`；`Closing` 事件在 `IsLocked` 时 `e.Cancel = true` 并提示。
- `src/StudyLock.App/Services/LockWindowController.cs`：`Apply(true)` 设上述属性，并启动 1.5 秒
  `DispatcherTimer` 反复 `SetForegroundWindow` + `SetWindowPos(HWND_TOPMOST)`，防止被其他窗口盖住。
- `src/StudyLock.App/Services/KeyboardLock.cs`：`WH_KEYBOARD_LL` 低级键盘钩子，吞掉
  `LWin/RWin`、`Alt+Tab`、`Alt+Esc`、`Alt+F4`、`Alt+Space`、`Ctrl+Esc`、`Ctrl+Shift+Esc`、`F11`、任何 Win 组合键。
- `src/StudyLock.App/ViewModels/MainViewModel.cs`：`IsLocked` 只在 `BootstrapDto.Locked && !TrainingMode` 时为真；
  `ExitCommand` 在锁定态只提示"请先完成契约"，不关窗口。

**手动验收**

1. 管理员执行 `StudyLock.Admin.exe lock on --days 1`，确认 `status` 显示"硬锁模式：已武装"。
2. 等时间窗（或把 `schedule` 设成当前时段）→ 界面自动全屏弹出。
3. 依次尝试：点窗口右上角（无按钮）、`Alt+F4`、`Alt+Tab`、`Win+D`、`Win+Tab`、`Ctrl+Shift+Esc`、任务栏右键关闭。
4. 预期：窗口不消失；`Alt+Tab`/`Win` 无效；`Ctrl+Shift+Esc` 可能弹出任务管理器（SAS 拦不住，见安全模型），
   但即便结束进程，第 2 条会把它拉回来。

---

## 2. 强杀界面 → 几秒内自动恢复 + 记违约

**实现**

- `src/StudyLock.Service/GuardWorker.cs`：每 `TickSeconds`（2 秒）调 `engine.Tick()`。
- `src/StudyLock.Engine/Guard/GuardEngine.cs` 的 `WatchdogLocked`：界面丢失 ≥3 秒且满足退避间隔 →
  `RecordViolationLocked(AppKilled, ...)`（首次）+ Critical 通知 + `IAppLauncher.TryLaunch`。
- `src/StudyLock.Service/UserSessionAppController.cs`：`IsRunning` 校验进程路径；`TryLaunch` 在 Session 0 用
  `WTSQueryUserToken` + `CreateProcessAsUser` 把界面拉进当前交互会话；
  存在 `.sha256` 清单时用 `AppBinaryVerifier` 逐条校验 exe 与 dll，失败则拒绝拉起并记 `AppBinaryMismatch`。
- 界面侧 `MainViewModel.RefreshAsync`：重新连上服务后若发现 `Locked` 且有 open 会话，直接进入学习页。

**手动验收**

1. 锁定状态下打开任务管理器 → "详细信息" → 结束 `StudyLock.App.exe`。
2. 预期：3~5 秒内全屏界面重新出现，会话剩余时间继续（不清零、不重置）。
3. 管理工具 `status` → "违约次数" +1，最近违约含 `AppKilled`"学习界面被强行结束"。
4. 反复杀 3 次：每次都会拉起；重复违约是否累加由引擎决定（当前只在首次丢失时记一次，避免刷屏）。
5. 二进制替换：把 `StudyLock.App.dll` 换成任意别的文件（先备份）→ 再杀界面 →
   预期：**拒绝拉起**，`status` 的最近违约出现 `AppBinaryMismatch`，`lastError` 指出哈希不符；
   换回原件后恢复正常。单测：`AppBinaryVerifierTests`（6 个）+ `WatchdogRecordsBinaryMismatchWhenHashCheckFails`。

---

## 3. 重启后仍锁定，并记一次违约

**实现**

- 服务 `start= auto`，Session 0 启动，早于任何用户登录。
- `GuardEngine.Start()`：`GetOpenSession()` 非空 → `LoadSessionIntegrityLocked` → 记 `RestartDuringSession`
  （除非检测到正常关机，见下）→ `_session = stored`。
- `WasSystemShutdownSince`：查系统事件日志 1074/6006/1075，命中则**不记违约**（Windows 更新触发的重启不该罚人）。
- `src/StudyLock.Engine/Guard/GuardEngine.cs` 的 `Tick()`：重启后按持久化的 `RemainingMs` 继续递减（不补扣、不重置）。
- 单测：`src/StudyLock.Tests/GuardEngineTests.cs` 的 `RestoresSessionAfterRestart`（引擎 dispose → 新引擎 `Start()` →
  会话仍在、违约 +1）。

**手动验收**

1. 锁定中直接重启（开始菜单 → 重启，不要用关机再开机）。
2. 登录后预期：全屏界面自动出现，剩余时间与重启前接近（少了关机那几十秒）。
3. `StudyLock.Admin.exe status` → 违约 +1，类型 `RestartDuringSession`。
4. 变体：用 Windows 更新触发重启（事件 1074）→ **不应**记违约（日志里会出现"检测到系统正常关机/重启"）。

---

## 4. 换 Windows 账号登录，仍然锁定

**实现**

- 状态在 `%ProgramData%\StudyLock\guard.db`（机器级），不在用户配置目录。
- 服务以 LocalSystem 运行，任何用户登录都面对同一个引擎。
- `UserSessionAppController` 用 `WTSGetActiveConsoleSessionId` 找当前活动会话，把界面拉进**当前**登录的用户会话。
- 因此：A 账号建立的会话，B 账号登录后看到的是同一个未完成会话，继续锁定。

**手动验收**

1. A 账号锁定中 → `Win+L` 锁屏 → 切换用户 → 用 B 账号登录（B 应是标准用户）。
2. 预期：B 登录后几秒内同样弹出全屏学习界面，显示的是 A 的契约（同一会话 id）。
3. B 若尝试结束界面，同样被看门狗拉回，违约记在同一个会话上。

---

## 5. 标准账号停不了服务、改不了状态

**实现**

- 服务账户 `LocalSystem`；标准用户没有 `SERVICE_STOP`/`SERVICE_CHANGE_CONFIG` 权限。
- 数据目录 ACL：`icacls /inheritance:r` + 仅 `SYSTEM` 与 `Administrators` 完全控制（`scripts/install.ps1`）。
- `guard.key` 经 DPAPI(LocalMachine) 加密，且文件本身在受 ACL 保护的目录里。
- 状态每次落库都带 HMAC；即使绕过 ACL 改了 `guard.db`，验签失败 → 记 `StateTampered` 并拒绝可信恢复。
- 管理管道 `StudyLock.Admin.v1` 只允许管理员；服务端额外用 `RunAsClient` 校验调用者令牌。

**手动验收（用标准用户账号）**

```powershell
# 都应失败
sc stop StudyLockGuard            # 拒绝访问
sc config StudyLockGuard start= demand   # 拒绝访问
notepad "C:\ProgramData\StudyLock\guard.db"   # 打不开（ACL）
StudyLock.Admin.exe status        # 需要管理员：UAC 提示或拒绝
```

预期：全部被拒绝；`StudyLock.Admin.exe` 在标准用户下启动会直接提示"请以管理员身份运行"（清单 `requireAdministrator`）。
再验证篡改检测：让管理员用 sqlite 改一行 `sessions`（不改签名）→ 重启服务 → `status` 显示完整性异常，违约 +1（`StateTampered`）。

---

## 6. 紧急出口可用，用后记违约

**实现**

- `GuardEngine.CreateEmergencyChallenge`：生成 10 字节 nonce，挑战码 `SL1.<会话短码>.<Base32 nonce>.<签发秒>`，
  10 分钟有效，一次性。
- `GuardEngine.SubmitEmergency`：解析 → 会话/短码/nonce/时间校验 → `EcdsaKeys.VerifyPayload(公钥, Normalize(code), 签名)` →
  成功则 `EmergencyReleased` + 解除武装 + 记 `EmergencyExitUsed` + Critical 通知。
- 界面：`src/StudyLock.App/Views/EmergencyWindow.xaml(.cs)` 显示分组后的挑战码、有效期、说明、签名/理由输入。
- 搭子工具：`StudyLock.Signer.exe sign --key buddy-private.pem --code "..."`。

**手动验收**

1. 管理员 `keygen`/`Signer keygen` 生成密钥对；私钥交给搭子，公钥用
   `StudyLock.Admin.exe publish samples\cet6-sample.csv --key .\buddy-public.pem` 登记（或已有词库时 `publish` 同文件）。
2. 锁定中点"紧急出口" → 记下挑战码。
3. 搭子 `Signer sign` → 把 Base64Url 签名发回 → 粘贴 → 提交。
4. 预期：立即解锁，界面回到首页；`status` 显示会话状态 `EmergencyReleased`、违约 +1（`EmergencyExitUsed`）、硬锁已解除。
5. 再用同一个挑战码提交 → 拒绝（`challenge_used`）；等 11 分钟用新码但旧签名 → 拒绝（`signature_invalid`）。

---

## 7. 等待期结束自动释放

**实现**

- 界面"放弃契约"→ 申请延迟释放（`Actions.RequestRelease`），写 `ReleaseState.Waiting` + `ReleaseDeadlineUtc`
  （`minReleaseDays`~`maxReleaseDays`，默认 7，可配 7~14），并通知搭子。
- 等待期每天提醒一次（`MaybeRemindReleaseLocked`，`meta.release.reminder_day` 去重）。
- `Tick()` 的 `CheckReleaseDeadlineLocked`：到截止时间 → `AutoReleased` + 解除武装 + 通知。
- 管理员可提前 `release approve`（立即释放）或 `release reject`（否决，清 deadline，继续锁）。

**手动验收**

- 快速路径：管理员 `release info` 看到 Waiting，`release approve --note "测试"` → 界面下一拍心跳收到 `ForceQuit` → 退出。
- 到期路径：把 `minReleaseDays`/`maxReleaseDays` 临时改成 1（`guardsettings.json` 或用 `config` 命令），
  申请释放后把系统时间前移 1 天（或直接改数据库 `release_deadline` —— 仅测试环境），重启服务 →
  下一 tick 自动释放，`status` 显示 `AutoReleased`。
- 单测覆盖：`AutoReleaseHappensAtDeadline`（引擎内推进 `ManualClock`）与 `AdminApprovalReleasesImmediately`。

---

## 8. 改系统时间不缩短倒计时

**实现**

- 倒计时由 `Stopwatch` 单调时钟驱动；墙钟只用于日志/窗口/到期日。
- `TimeGuard` 维护 `meta.clock.high_water`：墙钟回退 >2 分钟、或与网络时间差 >15 分钟 → `ClockTampered`。
- `SafeNow()` 在有网络样本且与墙钟偏差 >1 分钟时改用网络时间。
- 单测：`ClockTamperingIsRecorded`（`ManualClock.SetWallClock` 回拨 → 违约 +1、状态 `ClockTampered`）。

**手动验收**

1. 锁定中记下界面剩余时间（如 38:20）。
2. 把系统时间往**前**拨 2 小时（模拟"想让它快点到期"是反的；往前后拨都要测）：
   - 往**后**拨（回退）→ 预期：`status` 违约 +1 `ClockTampered`，倒计时不变慢/不变快；
   - 往**前**拨 → 预期：`JumpedForward`，同样记违约；剩余时间只按真实流逝减少。
3. 恢复自动同步：`w32tm /resync`，确认不再刷告警（30 分钟去重）。

---

## 9. `--dev-arm` 的安全边界

**用途**：开发阶段在不安装服务的前提下体验真实全屏锁定（`scripts\dev-lock.ps1`），
它是**开发工具**，不是正式解锁路径。

**实现与保险**

- `src/StudyLock.Engine/Guard/GuardEngine.cs` 的 `DevArm` / `DisarmDevLocked`：写入 `meta.dev.arm_marker`，
  记录单调时钟截止点；`Tick()` 到点必定撤防（恢复时间窗、结束会话、解除武装、清总到期日）。
- `Dispose()`：服务正常退出时先撤防；`Start()`：如果发现遗留 marker（服务被强杀），
  启动时立即撤防，**不会**让临时锁定变成常驻。
- `src/StudyLock.Service/Program.cs`：`#if !DEBUG` 时直接拒绝参数并返回 2；
  Debug 构建还要求 `--console` + 显式 `--data`、拒绝 `%ProgramData%\StudyLock` 与 `Program Files`、
  拒绝 Windows 服务宿主。
- 单测：`DevArmEnablesAllDayLockAndAutoDisarms`、`DevArmMarkerIsClearedWhenServiceStartsAgain`。

**验收步骤**

```powershell
# 1) 正常预览（会全屏，默认 5 分钟后自动解锁）
powershell -ExecutionPolicy Bypass -File scripts\dev-lock.ps1 -Minutes 2

# 2) Release 构建必须拒绝该参数（退出码 2）
dotnet build src\StudyLock.Service\StudyLock.Service.csproj -c Release
src\StudyLock.Service\bin\Release\net10.0-windows\StudyLock.Service.exe --console --data .\.tmp --dev-arm
echo $LASTEXITCODE    # 预期 2

# 3) 崩溃恢复：全屏期间在控制台 Ctrl+C 或结束服务进程，再启动服务
#    预期：日志出现"检测到上次开发锁定未正常解除，启动时自动撤防"，不再锁定
```

**通过标准**

- Debug 构建：`--dev-arm` 能拉起界面，到点自动解锁；会话状态为 `MaintenanceCleared`，无违约。
- Release 构建：不识别该参数；即使装了服务，普通用户也无法用它武装锁定。
- 遗留 marker 场景：重启服务后 `lock.armed=0`、`dev.arm_marker` 已清。

---

## 10. 锁定时间与单次时长可修改

**实现**

- 「设置」页（`src/StudyLock.App/ViewModels/SettingsViewModel.cs` + `Views/SettingsView.xaml`）：
  「只在指定时段锁定」+ 开始/结束（时、分下拉）+ 星期勾选。
- 学生侧动作 `Actions.SetScheduleUser = "schedule.set"` → `GuardEngine.SetScheduleByUser`：
  已武装或有进行中会话 → `GuardException("schedule_locked", ...)`；否则落盘并清 `meta.auto_session_day`。
- `ScheduleDto.Editable` / `LockedReason`：界面据此变只读并说明原因；管理员仍可 `schedule set`。
- 开始 == 结束 → `bad_schedule`（提示关闭时段开关来做全天锁定）。
- 首页第 4 个下拉「单次最长」30/45/60/90/120/180/240（默认 90 分钟）；
  `ContractViewModel.SelectedMinutes` 在"有效学习时长"超过最长时自动抬高最长；
  服务端 `CreateSessionLocked` 仍 clamp 10~720 分钟并保证 `maxDuration ≥ targetMinutes`。

**验收步骤**

```powershell
# 1) 训练模式：改时段并立即生效
src\StudyLock.App\bin\Debug\net10.0-windows\StudyLock.App.exe --training
#    → 右上角「设置」→ 勾选「只在指定时段锁定」→ 20:00–22:00 → 勾周一~周日 → 保存
#    → 页面显示"已保存：20:00–22:00，共 7 天。"，首页"锁定时间窗"同步更新
#    → 检查 %LOCALAPPDATA%\StudyLock\guardsettings.json 的 schedule

# 2) 武装后学生改不了（服务端拒绝，不只是 UI 灰显）
StudyLock.Admin.exe lock on --days 1
#    界面再进设置 → 只读 + 提示"契约已生效：每天锁定时段只能由管理员修改"
#    直接发管道请求 schedule.set → 返回 code=schedule_locked

# 3) 单次最长写进契约
#    首页选「单次最长 30 分钟」→ 开始学习 → StudyLock.Admin.exe status 显示剩余 30 分钟
```

**通过标准**

- 时段修改即时生效、写入 `guardsettings.json`，首页/统计页摘要同步。
- 契约武装后：界面只读 + 服务端 `schedule_locked`；管理员 `schedule set` 仍可用。
- 单次最长进入会话契约并受 10~720 分钟兜底；到点 `TimedOut` 并记违约。
- 自动化：`UserCanSetDailyScheduleBeforeTheContractIsArmed`、`ScheduleCannotBeChangedByStudentOnceArmed`、
  `ScheduleRejectsIdenticalStartAndEnd`。

---

## 11. 强制模式（v4）：邀请、任务包、签名解锁

```powershell
# 前置：发布版或 Debug 版界面 + 一个可用的服务（控制台模式即可）
#   服务：StudyLock.Service.exe --console --data .\dev-data
#   界面：StudyLock.App.exe --training        （训练模式不锁屏，但强制模式页可用）

# 1) 没有监督人时不能开启
#    「强制模式」→ 直接填结束日期 → 点开启 → 提示 code=no_supervisor

# 2) 邀请 → 网页生成密钥 → 登记
#    「强制模式」→ 生成监督人邀请 → 复制邀请码
#    浏览器打开 web/invite.html → 粘贴 → 生成密钥 → 下载 studylock-private.pem → 复制确认码
#    粘回 App → 提示"已登记 1 位监督人"，公钥列表出现指纹

# 3) 开启强制模式
#    结束日期填 30 天后 → 开启 → Armed=true，总到期日显示
#    把结束日期改成更早 → 提示只能延长（end_date_cannot_shrink）

# 4) 任务包：伪造成本与边界
#    网页 web/publish.html 填目标/设备标识/版本 1 → 生成 SLT1…
#    App 导入 → 今日目标变成"更严"的那个
#    再导入同一版本 → task_replay；把设备标识改成别的 → device_mismatch
#    发布者签的任务包可以导入，但发布者签的解锁码不能解锁

# 5) 签名解锁
#    开始一个会话（训练模式即可）→ 「想提前结束」→ 得到 SL1… 挑战码
#    监督人 web/unlock.html 粘贴挑战码 + 私钥 → 得到 SLU1… 应答码
#    粘回 App → 解锁成功；status 里能看到 1 条 EmergencyExitUsed 违约
```

通过标准：

- 没有监督人时开启被拒；登记后能开启。
- 改过任何一个字节的确认码/任务码/应答码都验签失败（`signature_invalid`）。
- 同一签发者旧版本回放被拒（`task_replay`）；异设备任务包被拒（`device_mismatch`）。
- 发布者签名的解锁请求被拒（`signature_invalid`），监督人签名的成功。
- 武装后把自设目标往低处改被拒（`goal_reduced`）。
- 结束日期只能延长；到期后 `IsArmedNow` 为 false。
- 单测覆盖：`ForcedModeTests`（11 个）+ `WebPageJsonShapeIsAcceptedByServer`。
## 附：发布与冒烟检查单

```powershell
# 1) 构建 + 单测
dotnet build StudyLock.sln -c Release
dotnet test src\StudyLock.Tests\StudyLock.Tests.csproj

# 2) 发布 + 安装（管理员）
powershell -ExecutionPolicy Bypass -File scripts\build-release.ps1
powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -HardenTaskManager

# 3) 服务与管道
StudyLock.Admin.exe status
StudyLock.Admin.exe ping
powershell -ExecutionPolicy Bypass -File scripts\smoke-test.ps1 -Cards 4

# 4) 收工前一定要解除武装（避免把自己的机器锁死）
StudyLock.Admin.exe lock off
```
## 12. 虚拟机实测记录（2026-11-26）

环境：VirtualBox 7.2.22 上的 Windows 11 家庭版（build 26300，4 GB），自包含发布包 `dist\StudyLock`（Release，136 MB），用 `scripts\install.ps1` 真装服务（LocalSystem、开机自启），数据目录 `C:\ProgramData\StudyLock`。

| # | 验收项 | 结果 | 证据 |
|---|--------|------|------|
| 1 | 安装服务并开机自启 | 通过 | `Get-Service StudyLockGuard` = Running；重启后自动 Running |
| 2 | 没有监督人不能武装 | 通过（单测） | `no_supervisor`；VM 上按顺序完成邀请→确认码→登记后才武装成功 |
| 3 | 邀请链接 → 监督人确认码 → 服务登记 | 通过 | `invite.create` 出 `SLI1`，宿主 `Signer confirm` 出 `SLC1`，`invite.register` 返回指纹 `5852009C2A62FD38` |
| 4 | 武装后全屏界面自动拉起 | 通过 | 18:07:50 自动建会话，截图见「内置示例词库…锁定中」 |
| 5 | Alt+F4 / Win / Alt+Tab 退不出 | 通过 | 注入 `38 3e be b8`、`e0 5b e0 db`、`38 0f 8f b8` 后界面仍在，PID 不变 |
| 6 | 强杀界面 → 看门狗数秒拉起并记违约 | 通过 | 杀 PID 1596 → 12 秒内拉起 PID 888，新增「学习界面被强行结束」 |
| 7 | 重启服务 → 会话保留 + 记重启违约 | 通过 | 恢复会话 `6b8115b6…`（剩余 44 分）、新增「会话未完成时重启/关机」 |
| 8 | 改系统时间 → 记违约、倒计时不变短 | 通过 | 回拨 2 小时：`ClockTampered`；剩余 2523850 → 2511849 ms（仍在递减） |
| 9 | 标准账号停不了服务、改不了状态 | 通过 | `student` 执行 `sc stop` → `OpenService FAILED 5: Access is denied`；列 `C:\ProgramData\StudyLock` 被拒 |
| 10 | 完成契约自动解锁 | 通过 | 管道答满 30 词 × 2 连对：`pct=1 completed=True`，随后 `locked=False`、`completedSessions=1` |
| 11 | 监督人签名解锁可用且记违约 | 通过 | `SLU1` 应答码 → `released=True`，违约数 +1，强制模式关闭 |
| 12 | 发布者签名不能解锁 | 通过 | 发布者私钥签名 → `signature_invalid`「发布者的签名不能解锁」 |
| 13 | 武装后自设目标不能降 | 通过 | `goal.set(words=5)` → `goal_reduced`「目标只能加不能减」 |
| 14 | 结束日期只能延不能缩 | 通过 | `forced.enddate` 早于当前 → `end_date_cannot_shrink` |
| 15 | 延迟释放申请进入等待期 | 通过 | `release.request` → `state=waiting`，剩余 604800000 ms（7 天），界面显示「等待至 2026-12-03 18:23」 |
| 16 | 违约记录可查 | 通过 | `stats` 列出 AppKilled / RestartDuringSession / ClockTampered / EmergencyExitUsed 各条 |

截图证据：[docs/images/vm-lock.png](images/vm-lock.png)（锁定界面）、[docs/images/vm-lock-start.png](images/vm-lock-start.png)（首次自动拉起）。

补充说明：

- 管理管道（`StudyLock.Admin.v1`）在「session 0 的自动化会话」里连不上（服务端 `RunAsClient` 在取消管理员校验时会挂起），所以 `release.approve/reject`、`publish` 等管理员动作在 VM 上改用单测验证；真机上请从桌面用 `StudyLock.Admin.exe`（会弹 UAC）。
- 任务包（`SLT1`）的导入、回放拦截、异设备拦截、发布者签名的任务包可用性，均在 `ForcedModeTests` 里覆盖（VM 没有给任务包签名的命令行工具）。
- 「换一个 Windows 账号仍然锁」未在 VM 上单独跑（只开了一个桌面会话）：逻辑上锁定状态在服务里、与会话无关，单测 `RestartDuringSessionRecordsViolationAndKeepsLock` 覆盖了重启后仍锁定这条路径。
- 观察到一次瞬时现象：新会话开始后界面首次拉起约 4 秒就退出，看门狗随即重新拉起并稳定；已把「从未见过界面运行就记 AppKilled」的误报修掉（见 `WatchdogDoesNotRecordKillWhenAppNeverStarted`），剩下这次是「确实看到过运行、随后消失」，按设计记违约。
## 13. 界面重做（设计稿）与严格测试（2026-11-27）

依据：`C:\Users\qixia\Downloads\背单词 + 强制模式 UI 设计.pdf`（8 页：今日 / 背诵 / 严格测试 / 锁定屏 / 导入词表 / 设置 / 监督人 / 监督人网页）。

### 实现要点

- 主题：暖白 `#F5F4EF`、白卡片、`#E4E1D7` 细边、墨黑 `#1B1A17`、深青绿 `#0E6B5C`；自绘 ComboBox / ScrollBar / 进度条 / 按钮，禁用态灰底灰字。
- 页面：`TodayView` / `MemorizeView` / `TestView` / `LockView` / `DecksView` / `StatsView` / `SettingsView` / `ForcedModeView`，旧的 `ContractView` / `StudyView` / `DoneView` / `DashboardView` 已删除。
- 结算方式改成"背完 + 严格测试"：`RecomputeProgressLocked` 里只有 `session.TestPassed` 才能完成（分钟目标除外）；背诵阶段答对不再直接算完成。
- 严格测试规则：当天词量 `required = min(TargetWords, 词库张数)`，通过线 `ceil(required * 0.9)`，允许错 `required - 通过线` 题；选择题 4 选 1，每 5 题 1 道拼写；每题 20 秒（+3 秒宽限）；不能回退；错超上限立即失败；失败后必须把错词复习一遍才能重考（`review_required`）。

### 手工验收步骤

```powershell
# 训练模式（不锁屏、不装服务）
dist\StudyLock\StudyLock.App.exe --training

# 1) 今日页：三步（背诵 / 严格测试 / 今日完成），第 1 步显示 x / 30
# 2) 点「开始训练 / 继续背诵」→ 背诵页评 1 / 2 / 3，进度条与计数同步
# 3) 背满 30 个后回「今日」→「开始测试」变绿 → 测试页：
#    - 右上角倒计时，红色进度条随题推进
#    - 选项 4 个；每 5 题出现拼写框
#    - 故意答错到超过上限 → 结果页「未通过」，会话仍然 Active（锁定不会解除）
#    - 回今日再点测试 → 提示先复习错词（review_required）
# 4) 全对 → 结果页「通过」→ 今日页第 3 步完成，会话 Completed
```

### 证据

- 截图：`docs/images/ui-today.png`、`ui-memorize.png`、`ui-settings.png`、`ui-forced.png`
- 自动化：`dotnet test` → 100 通过 / 0 失败（含 `LockedSessionCompletesOnlyAfterPassingStrictTest`、`FailedTestKeepsTheLockAndRequiresReviewingWrongWords`、`TrainingSessionDoesNotFreezeTheDailySchedule`、`StaleTrainingSessionIsClosedOnRestartWithoutViolation`）
- 界面冒烟：`dotnet build StudyLock.sln` → 0 警告 0 错误；UIA 自动点选五个页面并截图，无绑定错误（`Percent` 只读属性已改 `Mode=OneWay`）

### 已知差异

- 设计稿里"播放发音"用系统语音（SAPI），没有音频文件；没装语音包时按钮会提示"这台机器没有可用的语音组件"。
- 设计稿第 8 页（监督人网页）沿用 `web/invite.html` 的现有版式，只把文案/按钮对齐到新说法。
### 训练会话不冻结设置（2026-11-27 修复）

问题：只要"训练模式"里还挂着一个未结束的会话，`Schedule().Editable` 就是 false，设置页的时段下拉与"只在指定时段锁定"勾选框整体变灰，看起来像"不能改、也不能取消打勾"。

修复：

- `GuardEngine.Schedule()` / `SetScheduleByUser()` 只把**非训练**的进行中会话当作"契约生效"；训练会话没有契约效力，不再冻结时间窗。
- 启动时清理过期训练会话：开始日期早于今天、或超过 12 小时没有心跳的训练会话，自动置为 `Abandoned` 并给出理由，**不记违约**。
- 新增单测 `TrainingSessionDoesNotFreezeTheDailySchedule`、`StaleTrainingSessionIsClosedOnRestartWithoutViolation`。

手工验收：训练模式 →「设置」→ 勾选框可勾可取消 → 保存后 `%LOCALAPPDATA%\StudyLock\guardsettings.json` 的 `schedule.enabled` 随之变化。
补充（同日）：勾选框文案改成"只在指定时段锁定（不勾选 = 全天锁定）"，并让时分下拉在**取消勾选后仍然可点**——原来取消勾选会把四个下拉一起变灰，看起来像"点不动"，其实是引擎把"未启用时段"当成"全天锁定"（更严格）。时间值在取消勾选时保留，重新勾上立即恢复。

- 单测：`dotnet test` → 98 通过；手工：鼠标点勾选框 `On → Off` 后四个下拉 `IsEnabled=True`，保存后 `schedule.enabled=false`，再勾回来保存恢复 `true`。
### 界面"点了没反应"（2026-11-27 修复）

问题：背诵页的「不认识 1 / 模糊 2 / 认识 3」「放弃本次契约」「紧急出口」看起来都没反应；严格测试页的呈现也不对。

原因：按设计稿重写界面时，`MemorizeViewModel`、`TestViewModel`、`TodayViewModel`、`LockViewModel`、`DecksViewModel`、`StatsViewModel` 用的是**普通自动属性**（`{ get; private set; }`），没有 `INotifyPropertyChanged`。WPF 只在初次绑定时读一次值，之后模型怎么变，界面都不刷新——答案其实每次都写进了 `guard.db`（`answers` 表能看到记录），只是屏幕上的单词、计数、反馈一直停在第 1 张。

修复：六个 ViewModel 全部改成 `ObservableObject` + `[ObservableProperty]` partial 属性（CommunityToolkit.Mvvm 8.4.2），派生属性用 `[NotifyPropertyChangedFor]`，命令可用性用 `[NotifyCanExecuteChangedFor]`。

验收：`dotnet test` → 98 通过；UIA 自动"开始训练 → 点认识 3"后，单词变化、计数 `第 3 / 30 个`、出现「记住啦。」，截图见 `docs/images/ui-memorize-after-fix.png`。

### 严格测试"单词不变 / 判错"（2026-11-27 修复）

问题：测试页里单词一直是同一个；点明明正确的选项，却提示"超时，这题算错"。

两个根因：

1. **重新进入测试页时沿用了旧的出题时间**。测试进行中离开页面、过一会儿再进来，`StartTest` 见 `TestActive=true` 就原样返回旧状态，而 `TestQuestionUtc` 还是几分钟前的；界面又把服务端算出来的"剩余 0 秒"当成"没给过"重新显示 20 秒。于是看起来还有 19 秒，实际一点就超时判错；题目也永远停在同一道。
2. **离开测试页时计时器没有停**。`TestViewModel` 在构造函数里启动 20 秒计时器，切到别的页面后计时器继续跑，到点由已经脱离界面的 ViewModel 自动提交一次"超时"，把用户根本没在看的题记成答错。

修复：

- `GuardEngine.Test.StartTest`：恢复进行中的测试时，如果当前题的出题时间已超过 20 + 3 秒宽限，就**从此刻重新起算**这一题的 20 秒（`TestQuestionUtc = now` 并落库）再返回状态，不再拿旧时间戳判超时。
- `TestViewModel`：服务端给的剩余秒数 ≤ 0 时立即按超时提交，不再假装还有 20 秒；新增 `Deactivate()` 停表。
- `MainViewModel.CurrentPage`：切换页面时若离开的是测试页，先 `Deactivate()` 再换页（含被替换掉的旧页面）。
- 新增单测 `ReenteringTheTestPageRestartsTheQuestionTimer`：出题后把时钟推进 30 秒再造一次 `StartTest`，断言剩余时间回到 15 秒以上，且点正确选项 `Accepted && Correct && !TimedOut`。

验收：

- `dotnet build StudyLock.sln` → 0 警告 0 错误；`dotnet test` → **100 通过 / 0 失败**。
- UI 实测（4 词词库、训练模式）：背 4 词 → 开始测试（第 1 题 accelerate）→ 切到「进度」35 秒 → 回「今日」→ 重新测试 → 剩余 `00:19`（重新计时）→ 点「v. 加速；促进」→ 进入第 2 题、显示「答对了。」、「答对 √1」。修复前同一路径会显示"超时，这题算错"。
- `dist\StudyLock` 已重新发布（`StudyLock.App.dll` 哈希 `a1c23145d7e43f66f8d098b6eb90626ec9d250e3d623fcdd74a548694cdcad4c`）。

### 背诵计数"一次跳两个"（2026-11-27 修复）

现象：背诵页顶部"背诵新词 · 第 N / 30 个"每答一张卡片却 +2（1 → 3 → 5）。

两个原因：

1. `Introduced` 把"刚答的那张卡"和"刚展示出来的下一张卡"都算成了新引入：`Answer` 里对已答题做 `Seen++`，同一次又给下一张做 `MarkShownLocked`（0 → 1），于是一次作答让计数 +2；UI 又用 `introduced + 1` 显示。
2. `BuildViewLocked` 每次被调用（每 5 次心跳刷新视图）都会重新挑一张新卡并标成"已展示"，数字继续往上蹿。

修复：

- `MarkShownLocked` → `EnsureIntroducedLocked`：只有 `Seen == 0` 时才置 1，重复调用无副作用；`Answer` 的下一张卡与 `BuildViewLocked` 选出的卡都走它。
- `PickCardLocked` 新增优先级 0：**已经展示出去、还没作答的那张卡**（`Seen > 0 && LastCorrect == null`）继续返回（`reason = "current"`），刷新视图不再换牌。
- 测试开放门槛从 `introduced`（看过）改为 `reviewed`（作答过，`LastCorrect != null`），避免最后一张刚显示出来测试就开放。
- UI 计数改为 `Math.Clamp(introduced, 1, target)`，`TodayView` 的"背诵新词 x / 30"用 `introduced - 1`（当前这张还没作答）。
- 新增单测 `CardCounterAdvancesByOnePerAnswer`：开局 `Introduced == 1`，之后每答一张断言 `answered + 1 == view.Test.Introduced`。

验收：

- `dotnet build StudyLock.sln` → 0 警告 0 错误；`dotnet test` → **100 通过 / 0 失败**。
- UI 实测（debug 与 dist 各一遍，训练模式）：`第 1 / 30` → `第 2` → `第 3` → `第 4` → `第 5`，每次作答只 +1。
- `dist\StudyLock` 已重新发布（`StudyLock.App.dll` 哈希 `7f6bda05858e22a42fc71423ce84f22a4d4a8c5d0cb001117c62f6adff6b76ec`）。

### "会话已过期，请重新开始"（2026-11-27 修复）

现象：背诵页点评级时提示"会话已过期，请重新开始"，而且点「开始训练」回来的还是同一个会话，答题一直失败。

原因：引擎把"开场超过 12 小时还没结束"的会话判为超龄并拒绝答题（防止跨夜挂着刷时长），但只是抛错——超龄会话仍然算"进行中"，`StartSession` 见到进行中会话会原样返回，于是卡死。

修复：

- 新增 `IsSessionStale`（`now - StartedUtc > 12h`）与 `CloseStaleSessionLocked`：训练会话结束为 `Abandoned` 并写明原因、**不记违约**；强制锁定会话结束为 `TimedOut` 并记一次超时违约（防止靠挂满 12 小时绕过契约）。
- `Answer`：遇到超龄会话先结束它，返回 `Accepted=false` + 可读原因（不再抛 `stale_session`）。
- `Heartbeat`：遇到超龄会话结束它并返回 `ForceQuit`，界面自动回「今日」。
- `StartSession` / `View`：遇到超龄会话先结束，再新建/自动建会话，不再返回旧会话。
- 新增单测 `StaleTrainingSessionEndsOnAnswerAndAllowsStartingAgain`：把时钟推进 13 小时后答题 → 被拒、会话变 `Abandoned`、无违约、再开新会话 id 不同。

验收：`dotnet build StudyLock.sln` 0 警告 0 错误；`dotnet test` → **101 通过 / 0 失败**；`dist\StudyLock` 已重新发布。

### 严格测试结果页显示不全 / 结果数字不对（2026-11-27 修复）

现象（用户截图）：测试失败后结果页只露出半截，底部「回今日 / 复习错词 / 重新测试」被裁掉；标题写"第 14 / 30 题"；结果数字是"0 / 30，需要 27"（明明刚答过）。

根因有四条：

1. **结果页比窗口高，但页面没有滚动**；中途试过给整页套 `ScrollViewer`，结果它以无限宽度测量，`*` 列塌缩，主卡只剩约 370px 宽。
2. `TestStateLocked` 只在"测试进行中"分支里填 `Answered/Correct/Wrong`，测试一结束这三个值归零 → 结果页永远显示"答对 0"。
3. 标题题号用了会话级 `state.Answered`（含背诵阶段的答题数）→ 显示成"第 14 题"。
4. `SubmitAsync` 在 `Finished` 分支里直接 `return`，没有把服务端返回的最终状态套回界面 → 侧栏还停在上一次的"答错 ×1"。

另有一处口径不一致：`TestStateLocked.MaxWrong` 用 `Max(0, required - PassLine)`，而真正判失败用的是 `BuildTestPlanLocked.MaxWrong = Max(1, ...)`，小词库时界面会说"还能错 0 题"。

修复：

- `src/StudyLock.Engine/Guard/GuardEngine.Test.cs`：`Answered/Correct/Wrong` 在 `TestStateLocked` 开头统一赋值（`Answered = TestCorrect + TestWrong`，不用 `TestIndex`，因为失败/超时那一题不会让它自增）；`MaxWrong` 统一为 `Math.Max(1, required - PassLine)`。
- `src/StudyLock.App/ViewModels/TestViewModel.cs`：结果态（`state.Current is null`）清空题目区（`Prompt/Word/Phonetic/Options`，`IsMultipleChoice=false`）并停表；新增 `IsQuestionVisible => !Finished`，XAML 用整块 `StackPanel` 控制，结果页只留反馈 + 结果 + 三个按钮；`SubmitAsync` 在 `result.SessionCompleted || result.Finished` 时先 `Apply(result.State)` 再返回，侧栏数字才不会停在上一题。
- `src/StudyLock.App/Views/TestView.xaml`：根 `Grid` 去掉 `HorizontalAlignment="Center"`（否则不拉伸、只按内容宽度排，左列被压到 370px）；左列单独包一层 `ScrollViewer`（`VerticalScrollBarVisibility=Auto`、`HorizontalScrollBarVisibility=Disabled`），侧栏固定不滚；标题与倒计时改成两列 `Grid`，倒计时 `Auto` 列靠右，长标题用 `TextTrimming`，不再互相压住。

验收：

- `dotnet build StudyLock.sln` → 0 警告 0 错误；`dotnet test` → **101 通过 / 0 失败**。
- UI 实测（4 词词库、训练模式、出错两次触发失败）：结果页完整显示"这次没过 / 答对 0 / 4，需要 4。先复习答错的词，再来一次。"与三个按钮；侧栏"答对 √0 答错 ×2"；标题"严格测试 · 共 4 题"；题目区已收起。证据：`docs/images/ui-test-result.png`。
- `dist\StudyLock` 已重新发布（含本次界面与引擎修复）。

### 监督人网页"解析邀请码"点了没反应（2026-11-27 修复）

现象：用浏览器打开 `web/invite.html`，粘好 `SLI1...` 邀请码后点「解析邀请码」没有任何反应（也没有错误提示）。

根因：`web/lib.js` 末尾导出对象里混进了一段字面量 `` `r`n ``（早期用 PowerShell 写文件时把换行写成了转义文本），导致整个 `lib.js` **语法解析失败**。脚本没加载成功 → 页面里所有按钮的事件监听都没注册 → 点什么都没反应（页面本身照常显示，所以看起来像"按钮坏了"）。

修复：

- `web/lib.js`：把 `splitCode,`r`n extractCode,` 改回正常的换行；`node --check web/lib.js` 通过。
- `scripts/build-release.ps1`：发布 dist 时对 `web/*.js` 跑一次 `node --check`（找不到 node 就告警跳过），避免"网页脚本根本没解析"这种问题再混进发布包。

验收：

- `node --check` 全部通过；用无头 Edge 打开页面脚本做解析测试 → `OK role=supervisor`（`web/` 与 `dist\StudyLock\web\` 各验一次）。
- 同一份 `lib.js` 现在能被 `SL.parseInvite()` 正确解出 `inviteId/device/role/name/expiresUtc`，空白与换行会被自动去掉。

### 锁定屏里背完单词后找不到"进入测试"的入口（2026-11-27 修复）

现象（用户反馈 m05044）：强制模式锁屏后，把当日单词背完，界面上没有任何进入严格测试的入口，只能一直背着或走放弃流程，"差点被锁死"。

根因有三条：

1. `src/StudyLock.App/Views/MemorizeView.xaml` 从来没有渲染测试入口——`MemorizeViewModel` 里算了 `CanTest` 与 `TestHint`，但 XAML 只放了三个评级按钮和"放弃/紧急出口"，背完单词后无路可走。
2. `src/StudyLock.App/Views/LockView.xaml` 的"开始测试"按钮**没有绑 `IsEnabled`**：测试没开放时照样能点，`StartTest` 抛 `review_required` / `test_not_ready`，而锁屏时顶栏与底部状态栏都随 `ShowNav` 隐藏，错误提示看不见，于是像"点了没反应"。
3. 出错时只写 `ErrorMessage`，没有任何"下一步该做什么"的说明，人被留在锁定屏里。

修复：

- `MemorizeView.xaml`：新增独立测试入口条，`TestHint` 说明当前为什么能/不能测试，右侧"开始严格测试"按钮绑 `TestCommand` 与 `IsEnabled="{Binding CanTest}"`；退出按钮移到下一行。
- `LockView.xaml`：测试按钮补 `IsEnabled="{Binding CanTest}"`；新增 `TestHint`（还差几个词 / 先复习上次答错的 N 个词）与红色 `NoticeText` 两行。
- `LockViewModel.cs`：新增 `TestHint`、`NoticeText`、`HasNotice`、`Notice(string)`，`Apply` 按 `Test.Available / Attempted / Passed / WrongToReview` 生成提示。
- `MemorizeViewModel.cs`：新增 `NoticeText / HasNotice / Notice()`，显示在卡片下方。
- `MainViewModel.cs`：`EnterTestAsync` 捕获 `review_required` / `test_not_ready` 时把原因写到当前页并自动跳到背词页（错词优先出现），不再静默失败；新增 `ErrorCode(Exception)` 同时识别 `GuardClientException` 与 `GuardException`。
- `MainWindow.xaml`：底部状态栏不再随 `ShowNav` 隐藏，锁定状态下任何错误都可见。

验收：

- `dotnet build StudyLock.sln` → 0 警告 0 错误；`dotnet test` → **101 通过 / 0 失败**。
- UI 实测（训练模式、全新会话）：背词页出现"开始严格测试"按钮，未背完时 `enabled=False`、提示"背完 30 个词后开放（还差 30 个）"。
- `dist\StudyLock` 已重新发布：`StudyLock.App.exe` `385659a4…`、`StudyLock.App.dll` `34c0316a…`。

### 背完单词后计数停住 / 连点提示"太快"（2026-11-28 修复）

**现象**：锁定模式下背到 30 / 30 后数字不再变化，看起来"卡住了"；连续快速点击评级按钮时提示"这次答得太快，不计入统计"，卡片却换了，像是点了没反应。

**根因**：

1. 计数只统计"已经出现在屏幕上过的不同卡片数"，达到目标词数后必然停在 30 / 30，界面没有说明"已经背完，去做测试"。
2. 250 毫秒的最小答题间隔拦截了连点：那一击不计入统计，但卡片仍被换掉，进度看起来不动。
3. 评级按钮可以获得键盘焦点，按住回车 / 空格会触发键盘自动重复，短时间内连续提交。

**修复**：

- GuardEngine.Answer：间隔不足 250 ms 的提交不再换卡，返回同一张卡并在 Feedback 里说明原因（"这张卡会留在屏幕上，慢一点再点一次"）。
- session_cards.seen 不再对同一张卡重复累加（用 Math.Max(1, seen)）。
- 背词页计数在达到目标后显示"已背完 30 / 30 个"，测试入口同时开放。
- 三个评级按钮 Focusable="False"，避免回车 / 空格的键盘重复触发连点。
- 新增单测：过快答题不换卡、Test.Introduced 不变。

**验收**：dotnet test 101 通过；发布版实测两个评级点击分别计数、卡片按预期前进；背满目标后显示"已背完"。

### 放弃 / 紧急出口对话框里打字会被打断（2026-11-28 修复）

**现象**：锁定模式下打开"放弃本次契约"或"紧急出口"对话框，理由输入框打几个字就失去光标，必须重新点一下才能继续输入。

**根因**：锁定态每 1.5 秒执行一次的"抢回前台"逻辑 LockWindowController.Reassert() 只判断"前台窗口是不是主窗口"，一旦用户把焦点移到本进程的对话框上，就被当成"跑到别的程序去了"，于是每次定时器触发都把前台抢回主窗口 —— 输入框随之失去键盘焦点。

**修复**：

- Reassert() 先检查前台窗口是否属于本进程（GetWindowThreadProcessId），属于就只维持置顶、不再调用 SetForegroundWindow。
- 本进程内有其它窗口处于激活状态（对话框）时，整个 Reassert() 直接跳过，连 Topmost 都不重设。

**验收**：锁定态打开放弃对话框，连续输入一段 60 字以上的理由并停顿 5 秒，焦点与文字都应保持。

### 一次性解锁码（SLK1，2026-11-28 新增）

**为什么**：签名解锁要求被锁住的人先把挑战码发出去。人真被锁在电脑前时，手机可能不在手边，这条路走不通。

**实现**：

- Core 新增 `UnlockTicket{Issuer, Device, Sequence, IssuedUtc, ValidUntilUtc?, Note?}` 与 `UnlockTicketCodec`（`SLK1.<payload>.<sig>`，签名文本 `SLK1.<payload>`）。
- 引擎 `GuardEngine.ForcedMode.UnlockWithTicket` 依次校验：格式、已登记监督人（`no_supervisor`）、签名且只认监督人（发布者 `signature_invalid`）、设备绑定、有效期、序号未用过；通过后把序号写入 `forced.unlock.used`，会话置 `EmergencyReleased`、记 `EmergencyExitUsed` 违约、解武装并向监督人发通知。
- 服务管道 `forced.unlock.ticket`；App 新增「输入一次性解锁码」入口（锁定屏与背单词页）+ `UnlockCodeWindow` 对话框；`web/unlock.html` 增加"生成一次性解锁码"区块（填指纹/设备/序号区间/有效期/备注，逐张签名）。
- 单测 3 个：一次性使用、发布者签名被拒、设备/过期绑定。

**验收**：`dotnet test` 104 通过；在训练模式界面点「输入一次性解锁码」能打开对话框，贴入非法码返回"应当以 SLK1. 开头"；监督人网页可生成多张码。

### 设置页显示构建时间（2026-11-28）

设置页底部新增 `构建 yyyy-MM-dd HH:mm`（取 `StudyLock.App.dll` 的写入时间）。用来确认"我现在跑的是不是刚发布的版本"——反馈问题时可先看这一行。
### 强制模式"已开启 / 未开启"自相矛盾（2026-11-28 修复）

**现象**：强制模式页写着"强制模式已开启、总到期日 2026-12-28"，今日页右侧却写"强制模式：未开启 / 监督人：— / 结束日期：—"。

**根因**：`TodayViewModel.LoadAsync` 里只有 `ServiceAvailable` 为真时才查 `ForcedStatusAsync()`。本机守护（没装服务）时这个标志是 false，于是永远拿到 null，界面就按"未开启"渲染。

**修复**：今日页无条件查询强制状态；查不到时显示"状态读取失败"，不再伪装成"未开启"。

**验收**：本机守护下打开今日页与强制模式页，两处都显示"已武装 / 监督人 / 结束日期 2026-12-28"。

### 今日目标显示"未设置"、实际却在按 30 词执行（2026-11-28 修复）

**根因**：`BuildGoalLocked` 只合并"本人自设"与"有效任务包"，两者都没有时返回空目标（`Describe()` 就是"未设置"）；而开会话时目标会取 `max(请求值, target.floor.words)`，所以实际仍按 30 词执行。

**修复**：合并结果为空时回退到持久化的 floor（`target.floor.words` / `target.floor.minutes`），来源标注"上次的目标"；只回退到 floor，不回退到默认 30 词（否则小词库会被顶到 30，测试都过不了）。

**验收**：强制模式页提示"今日目标 30 词 / 80%"，与今日页"背 30 词"一致；4 词词库的引擎测试仍能通过。

### 倒计时两秒一跳（2026-11-28 修复）

**根因**：背诵页与锁定屏的剩余时间只在 2 秒一次的心跳里刷新，所以数字每两秒跳一格。

**修复**：两个页面各加本地 1 秒 `DispatcherTimer`，心跳只用来校准；新增 `IInteractivePage.Deactivate()`，切换页面时停表（顺带解决"离开测试页后计时器仍在跑、把没看的题判超时"）。

**验收**：背诵页连续采样 `223:25 → 223:24 → 223:23 → 223:22`，每秒一格。

### 删除"训练模式"（2026-11-28）

界面不再出现"训练模式"：没装服务时改用"本机守护"（同一套规则，少掉服务级看门狗与 ACL），`--training` 参数删除，`allowTrainingMode` 置 false，启动命令与文档同步。

### 背诵页显示英文 reason（2026-11-28 修复）

卡片徽标原来直接显示引擎的 `current / retry / due / new / strengthen / reinforce`，现改为中文说明（"这张卡还没作答""上次答错了，再复习一次""到期复习""新词""再巩固一次""复习"）。

**本轮验证**：`dotnet build StudyLock.sln` 0 警告 0 错误；`dotnet test` 104 通过；界面实测两页状态一致、倒计时每秒一跳、徽标中文。

## 14. 2026-11-28 第二轮：词量、武装上限、拼写题与未到期卡

### 拼写题题干被裁切（用户反馈"有些卡片字太大了显示不全"）

**根因**：`TestView.xaml` 的题干用一个 54 号字的 `TextBlock`，选择题是单词（短），拼写题的题干却是整条中文释义，54 号字必然溢出卡片。

**修复**：`TestViewModel` 新增 `PromptFontSize`（选择题 54 / 拼写题 26）与 `PromptWrap`（拼写题 Wrap），题干 `TextAlignment=Center`、`MaxWidth=820`。

**验收**：10 题测试的第 5 题（拼写，题干"v. 修改；调整"）截图 `.ui-real\spell-q5.png`，题干单行完整显示，未被裁切。

### 完成后仍显示"未开启"，且没有解除武装

**修复**：`CompleteSessionLocked` 写 `session.done_day` 并 `SetArmedLocked(false)`；今日页在 `TodayCompleted` 时显示"强制模式：今日已完成 / 今天的任务完成了 / 30 / 30"；次日 `EnsureDailyArmLocked` 自动重新武装（`lock.auto_arm=0` 时不动，管理员 `lock off` 会写它）。

**验收**：单测 `FinishingTodayDisarmsAndTodayShowsCompleted`（完成即未武装、`TodayCompleted=true`、再开会话报 `not_armed`）；`CompletedDayRearmsOnTheNextDay`（推进 24 小时 + `Tick()` 后重新武装）。

### 新增"每日背诵词量"和"每次武装上限"

**实现**：`GuardOptions.DailyWords`（3~200，默认 30）、`ArmLimitMinutes`（0~1440，默认 240）、`AutoRearmDaily`；设置页新增卡片（两个下拉 + 自动重新武装勾选 + 保存按钮），走新协议 `settings.learning`；武装期间词量只能往上调（否则抬回 `target.floor.words`），武装上限一改立刻按 `now - limit` 起算。

**验收**：UIA 在隔离数据目录里把"每天背多少词"改成 20、"每次武装上限"改成 2 小时并保存，`guardsettings.json` 落盘 `dailyWords=20`、`armLimitMinutes=120`，首页标题变"背 20 词"、步骤一 `0 / 20`；单测 `ArmLimitDisarmsAndEndsTheSession`（到点自动解除、`AutoReleased`、违约 0 条）、`LearningSettingsCannotLowerDailyWordsWhileArmed`。

### 进度卡在 6 / 10（词库里的卡都"没到期"时）

**根因**：`PickCardLocked` 的"工作集还没凑够"分支只挑"到期且本会话没见过"和"完全没有 SRS 记录"的卡。若词库里所有卡以前都学过、下次复习还很远，这两个集合都为空，于是反复考已出现的 6 张，进度永远不动。

**修复**：该分支末尾加兜底——取"本会话还没见过的卡"里复习时间最早的一张（有 SRS 记录标 `due`，没有标 `new`）。

**验收**：新增回归 `CardsNotDueYetAreStillIntroducedUntilTheTargetIsReached`（把全部卡片的 `DueUtc` 设到 90 天后，仍能背到 3 / 3）；武装数据实测背 10 次显示"已背完 10 / 10 个"。

### 未武装时点"开始背诵"只弹一句报错

**修复**：今日页在未武装（且今天没完成）时于步骤一下方显示红字引导"开始学习前，先在右上角「强制模式」里开启每天的锁定；开启后才能开始背诵。"，`Step1Hint` 为空时自动折叠。

**验收**：未武装数据目录下今日页显示该提示，与"强制模式：未开启 / 下次 20:00 自动开启"一致。

**本轮验证**：`dotnet build StudyLock.sln` 0 警告 0 错误；`dotnet test` **109 通过 / 0 失败**。
## 15. 2026-11-28：删除紧急出口，新增解除监督人/发布人（SLD1）

**需求**：紧急出口不要了，只保留一次性解锁码；再加"解除监督人/发布人"，必须用被解除者本人签发的解除码。

**变更**

- 删除锁定屏的「监督人签名解锁」、背词页的「紧急出口」按钮与 `EmergencyWindow`（挑战码 → 签名 → 应答码这条交互）。
- 「强制模式」页保留「申请关闭」：挑战码/应答码的逻辑抽成 `IssueChallengeLocked()` 与 `VerifySignatureAndReleaseLocked(...)`，供关闭流程复用；`SLU1` 的校验顺序与违约记录不变。
- 新增解除码 `SLD1.<payload>.<signature>`：`KeyRevokeTicket` + `KeyRevokeCodec`；新动作 `forced.key.revoke`（`RevokeKeyRequest` / `RevokeKeyResultDto`）。
- `GuardEngine.RevokeKey`：验签（必须是被解除者本人的公钥）→ 设备绑定 → 一次性 nonce → 移除登记；解除最后一位时自动解除武装并写 `lock.auto_arm=0`。
- 界面：「强制模式」页新增「解除监督人 / 发布人」卡片；`web/revoke.html` 用私钥生成解除码（自动从私钥算出公钥指纹，P-256 SPKI 拼装与 C# 端一致）。
- `lib.js` 的默认码前缀加入 `SLK1|SLD1`，整段链接/粘文本都能抠出码。

**验收**

- `dotnet test` → **113 通过 / 0 失败**，新增：
  - `RevokeCodeMustBeSignedByTheKeyItRemoves`：发布者私钥签监督人解除码 → `signature_invalid`；本人签 → 只移除自己，另一位监督人仍在。
  - `RevokeCodeBindsDeviceAndCannotBeReplayed`：换设备 → `device_mismatch`；同一张码第二次 → `revoke_code_used`。
  - `RevokingTheLastKeyDisarmsForcedMode`：解除唯一监督人 → `NoKeysLeft=true`、`Disarmed=true`、未武装、提示含"自动关闭"。
  - `WebGeneratedRevokeCodeVerifiesAgainstItsPublicKey`：用 WebCrypto 生成的固定样例码（`web/revoke.html` 同一套编码）能被 C# 解析并验签，改签名尾字符即失败。
- UIA 实机（Debug 版）：强制模式页出现「解除监督人 / 发布人」卡片与「提交解除码」按钮；空提交提示"请先粘贴解除码（SLD1 开头）。"
- `node --check` 通过 `web/lib.js` 与 `web/revoke.html` 内联脚本。
## 16. 2026-11-28：武装期间"每日词量与武装上限"仍然可改

**现象**：强制模式已开启时，设置页「每日背诵与每次武装上限」的两个下拉和勾选框都是灰的、点不动，但下面的"保存每日词量与上限"按钮还是亮的——看起来像坏了。

**根因**：`SettingsViewModel.LearningEditable => CanEdit`，而 `CanEdit` 来自 `ScheduleDto.Editable`；服务端在武装时把 `Editable` 置 false（本意只是锁"每天几点锁"，防止自己改时间窗开后门），结果把词量和上限一起冻住了。保存按钮没有绑 `IsEnabled`，所以出现"按钮能点、值改不了"。

**修复**

- `SettingsViewModel.LearningEditable => true`：词量与上限不属于"锁定时段"，武装中也能调整，不再跟着时间窗变灰。
- `ScheduleDto` 新增 `Armed`（`GuardEngine.Schedule()` 填充），界面据此显示提示："强制模式已开启：每日词量只能往上调（调小会被抬回当前目标），新上限立即生效；'自动重新武装'暂时不能关。"
- 新增 `SettingsViewModel.AutoRearmEditable => !Armed`：武装期间"自动重新武装"勾选框锁上；服务端同时加 `auto_rearm_locked`，武装中想把 `autoRearmDaily` 从 true 改成 false 直接拒绝（否则等于给自己留明天的后门）。
- 服务端原有的"词量只能往上调、上限立即重新计时"逻辑不变。

**验收**

- `dotnet test` → **114 通过 / 0 失败**，新增 `ArmedModeStillAllowsChangingLearningSettingsButNotDisablingAutoRearm`：武装后 `Schedule().Armed=true / Editable=false`，词量 30→60、上限 90 分钟保存成功；把 `AutoRearmDaily` 改成 false 抛 `auto_rearm_locked`，配置仍是 true。
- UIA 实机（复制真实的武装数据目录到 `.ui-arm`）：设置页 6 个下拉里前 4 个时间下拉 `enabled=False`，最后两个"每天背多少个词 / 每次武装最长多久"`enabled=True`；提示文字命中"强制模式已开启…"；选中"40 个 / 天"并点保存后 `guardsettings.json` 落盘 `dailyWords=40`。