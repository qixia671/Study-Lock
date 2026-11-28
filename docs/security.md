# 安全模型与威胁分析

本文说明 StudyLock 保护什么、假设的对手是谁、每一层用什么机制、以及在什么情况下会失效。
**结论先行**：它防的是"本人一时冲动"和"低成本的绕路"，不是防有管理员权限、有物理接触、或愿意重装系统的对手。

---

## 1. 资产

| 资产 | 位置 | 泄露/篡改的后果 |
| --- | --- | --- |
| 当前会话状态（剩余时间、进度、是否完成） | `guard.db` 的 `sessions` 表 | 提前解锁、伪造完成 |
| 会话完整性签名密钥 | `guard.key`（DPAPI 加密） | 可伪造任意状态通过校验 |
| 违约/答题日志 | `guard.db`（`violations`/`answers`/`daily_stats`） | 抹掉证据 |
| 硬锁武装状态与总到期日 | `meta` 表 | 直接解除锁定 |
| 搭子公钥 | `buddy-public.pem` / `meta.emergency.public_key` | 换成自己的公钥即可自签放行 |
| SMTP 凭据 / Webhook URL | `guardsettings.json` | 通知被关闭或冒发 |
| 界面可执行文件 | `StudyLock.App.exe` | 换成"永远显示已完成"的假界面 |

---

## 2. 对手模型

| 对手 | 能力 | 本软件的应对 | 结果 |
| --- | --- | --- | --- |
| **A. 冲动型本人**（主要目标） | 点叉、Alt+F4、切窗口、拔电源、任务管理器结束进程 | 全屏置顶、键盘钩子、看门狗 3 秒拉起 + 记违约、重启后继续锁定 | 有效：每次绕路都留痕，且成本高于学习 |
| **B. 懂一点电脑的本人** | 标准用户下尝试停服务、改数据库、改系统时间、换账号登录 | 服务 LocalSystem（标准用户停不了）、数据目录 ACL、HMAC 校验、单调时钟 + 校时、ProgramData 按机器判定 | 有效：这些路径都需要管理员 |
| **C. 管理员本人** | 停服务、删库、改注册表、卸载重装、进安全模式 | 只能"留痕"不能"阻止"：卸载脚本要求管理员、重装后数据默认保留（除非 `-RemoveData`）；这是刻意保留的最终控制权 | **无效，设计如此** |
| **D. 拿到管理员密码的第三方** | 同 C | 同 C | **无效** |
| **E. 有物理接触的人** | 拔硬盘、Live USB、改 BIOS 时间、换系统盘 | 无全盘加密时不设防 | **无效**（家庭版无 BitLocker，见 README 的 VeraCrypt 建议） |
| **F. 本机恶意软件（同用户）** | 读用户可读的一切、注入进程、伪造管道客户端 | 管道 ACL 允许 Authenticated Users 连接用户管道（界面需要）；管理管道只允许管理员；界面不持有密钥 | 部分有效：能干扰显示，不能改权威状态 |

> 如果你的真实威胁是 C/D/E，先解决"谁掌握管理员密码"和"磁盘加密"，而不是加更多软件锁。

---

## 3. 分层机制

### 3.1 权限隔离

```
LocalSystem ── 服务（Session 0）：SQLite、密钥、状态判定、看门狗、管道服务端
     │  WTSQueryUserToken + CreateProcessAsUser（winsta0\default）
     ▼
普通用户 ── 界面（交互会话）：只显示、只上报，不写数据库、不持密钥
     ▲
     │  StudyLock.Admin.v1（仅 Administrators）
管理员 ── 管理工具：武装/维护/发布/释放决策
```

- 服务以 `LocalSystem` 运行（`sc create ... obj= LocalSystem` 默认），普通用户无 `SERVICE_STOP` 权限。
- 数据目录 `C:\ProgramData\StudyLock` 安装时执行 `icacls /inheritance:r`，只保留
  `NT AUTHORITY\SYSTEM:(OI)(CI)F` 与 `BUILTIN\Administrators:(OI)(CI)F`。子目录 `decks`/`published`/`logs`/`releases` 同样处理。
- 本机守护的数据落在 `%LOCALAPPDATA%\StudyLock`，不与安装版服务的 `%ProgramData%\StudyLock` 混用；本机守护没有服务级 ACL 保护，界面会明确标注。

### 3.2 状态完整性（HMAC）

- 每个 `StudySession` 有 `Canonical()`：把 id、起止时间、状态、词库、训练标记、违约数、答题数、
  学习秒数、**剩余时间桶**、释放状态与截止时间、契约规范化串拼成一行。
- 落库前 `Integrity = HMAC-SHA256(key, Canonical())`，十六进制大写。
- 读回时 `Verify`，失败：
  - 记 `StateTampered` 违约（同一会话只记一次，`meta.integrity.warned`）；
  - `IntegrityValid=false`，界面显示"状态校验失败"，引擎拒绝把它当作可信完成。
- `RemainderBucket() = RemainingMs / 5000`：每 5 秒才变一次，避免每个 tick 都重写签名，
  同时让"冻结剩余时间"这类篡改在 5 秒粒度上暴露。
- 密钥：32 字节随机，`ProtectedData.Protect(..., DataProtectionScope.LocalMachine)` 后写 `guard.key`。
  DPAPI 绑机器，复制到别的机器解不开；但同机任何能读该文件的用户都能解密——
  **ACL 才是真正的边界**，所以安装脚本必须收紧目录权限。

### 3.3 进程守护（看门狗）

- 服务每 `TickSeconds`（默认 2 秒）检查界面进程是否存活。
- 判定"存活"要求：进程名匹配 **且** `MainModule.FileName` 等于期望路径（防同名假进程）。
- 丢失持续 ≥3 秒才动作，且两次拉起之间至少间隔 `5 + AppLaunchAttempts×5` 秒（上限 60 秒），防止崩溃循环。
- 首次丢失记 `AppKilled` 违约并发送 Critical 通知；后续丢失只拉起不重复记。
- 拉起前若存在 `StudyLock.App.exe.sha256` 清单，先逐条比对；不符则**拒绝拉起**，记 `AppBinaryMismatch`，
  并在管理工具 `status` 里显示错误。清单由 `build-release.ps1` / `install.ps1` 生成，
  每行 `小写HEX 文件名`，**同时覆盖 `StudyLock.App.exe` 与 `StudyLock.App.dll`**——
  WPF 程序的真正代码在 dll 里，只校验 exe 等于没校验。兼容老格式（单行裸哈希 = 只校验 exe）。
  校验逻辑在 `src/StudyLock.Engine/Guard/AppBinaryVerifier.cs`，单测见 `AppBinaryVerifierTests`。

### 3.4 计时与时钟

- 会话倒计时使用 `Stopwatch`（QPC）单调时间，**不读墙钟**；墙钟只用于日志、时间窗与到期日。
- 持久化 `meta.clock.high_water`（见过的最大 UTC）。启动时读回。
- `TimeGuard.Observe` 每次 tick 检查：
  - 墙钟比高端水位线回退 **> 2 分钟** → `RolledBack`（可能是改时间，也可能是夏令时/对时，所以阈值放宽）；
  - 墙钟比上次观测前跳 **> 2 分钟** → `JumpedForward`；
  - 与最近网络样本偏差 > 15 分钟 → 判定前跳/后跳。
- 命中异常：记 `ClockTampered` 违约（30 分钟去重），并用 `SafeNow()` 继续——网络样本可用时优先用网络时间。
- 联网校时：`NetworkTimeProvider` 对 `microsoft.com` / `cloudflare.com` / `baidu.com` / `qq.com`
  发 `HEAD` 请求，取 `Date` 响应头，按 RTT 最小者为准，误差 = RTT/2 + 1 秒；
  成功间隔默认 15 分钟，失败 5 分钟后重试；全失败则纯用单调时钟。
- 结论：**改系统时间不会缩短倒计时**；倒计时前进只由服务进程的单调时钟驱动。

### 3.5 重启与关机

- 服务 `start= auto`，在用户登录前启动（Session 0），不依赖界面。
- 启动时若有 `Status=Active` 的会话：继续锁定、`RemainingMs` 按持久化值继续（不补扣、不重置）。
- 违约判定：查系统事件日志最近 500 条，若自"最后心跳 - 2 分钟"以来存在
  `1074`（计划内关机/重启，如 Windows 更新）、`6006`（事件日志服务停止）、`1075`（关机被取消前的清理）
  → 视为**正常关机**，不记违约；否则记 `RestartDuringSession`。
- 读事件日志失败（权限/服务未运行）时**按不正常处理**，宁可多记一次。
- 用户注销/切换用户：界面进程退出 → 服务看门狗发现丢失 → 记 `AppKilled` 并尝试拉起
  （下一个登录会话里会重新出现）。切换用户不会解除锁定，因为状态在机器级。

### 3.6 进程间通信

- 两个命名管道：
  - `StudyLock.Guard.v1`：`AuthenticatedUser` 可读写（界面用）；
  - `StudyLock.Admin.v1`：仅 `SYSTEM`/`Administrators` 完全控制。
- 两者都对 `NT AUTHORITY\NETWORK` 显式 **Deny**，避免通过 SMB 从别的机器连进来。
- 管理命令双重校验：
  1. 管道 ACL 只允许管理员连接；
  2. 服务端对每个管理连接执行 `pipe.RunAsClient(...)` 检查客户端令牌是否属于 Administrators；
     冒充失败或非管理员 → 返回 `forbidden`，连接关闭。
- `action` 以 `admin.` 开头且不是管理连接 → 直接 `forbidden`（纵深防御，防止 ACL 配错）。
- 消息是一行 UTF-8 JSON，`data` 为嵌套对象；服务端对每个请求做 `ProtocolVersion` 校验与异常映射
  （`GuardException`→业务错误码，`JsonException`→`bad_request`，其他→`internal` 且只记日志不外泄堆栈）。

### 3.7 监督人签名与一次性解锁码（ECDSA）

界面上的"紧急出口"入口已经删除：被锁住的人无法自己发起提前结束。现在只有两条提前结束的路，都要用到监督人的私钥：

- **提前结束（挑战码 → 应答码，`SLU1`）**：只能在「强制模式」页发起。
  - 挑战码结构：`SL1.<会话短码8位>.<Base32(nonce)>.<签发Unix秒>`，格式化成分组便于手抄。
  - 服务端只保存**公钥**（已登记的监督人公钥，或兼容旧版的 `buddy-public.pem` / `meta.emergency.public_key`）。
  - 校验顺序（任一失败即拒绝，错误码不泄露细节)：会话匹配与未使用（`challenge_used`）→ 未过期（默认 10 分钟，`challenge_expired`）→ 能解析（`challenge_invalid`）→ 会话短码一致（`challenge_mismatch`）→ nonce/签发时间逐字一致 → 有可用公钥（`no_buddy_key`）→ `VerifyPayload(publicPem, Normalize(code), signature)`（`signature_invalid`）。
  - 成功：`EmergencyReleased`、解除本次武装、记 `EmergencyExitUsed` 违约、Critical 通知监督人。
- **一次性解锁码（`SLK1`）**：监督人提前签好，绑定设备与序号，可选到期时间；一张只能用一次（meta `forced.unlock.used`），用后同样记 `EmergencyExitUsed` 并解除武装。

**解除监督人 / 发布人（`SLD1`）**：由被解除者本人用私钥签发解除票据，签名覆盖 `SLD1.<payload>`。

- 票据字段：`issuer`（可选，签发者公钥指纹）、`device`、`role`、`nonce`、`issuedUtc`、`validUntilUtc`、`note`。
- 校验：能解析 → 至少还有登记身份（`no_keys`）→ 设备匹配（`device_mismatch`）→ 未过期（`revoke_code_expired`）→ nonce 未用过（`revoke_code_used`，检查在验签之前）→ 找到候选公钥（`not_registered`）→ 验签（`signature_invalid`）→ 角色一致（`role_mismatch`）。
- 成功后从登记表移除该指纹，并把 nonce 记入 `forced.revoke.used`（最多保留 200 条）。
- **最后一位身份被解除时**：自动解除武装、停掉自动重新武装（`lock.auto_arm=0`），否则机器会变成"谁也没法解锁"的状态。解除本身不记违约。

**为什么不再保留紧急出口**：原来的设计是"被锁的人点按钮 → 生成挑战码 → 发给监督人 → 监督人签名"。这个通道要求被锁的人还能把码发出去，实际使用中往往做不到；而它的存在又让锁定屏多了一个"可以试试"的入口。现在只留下监督人事先签好的 `SLK1`（不需要现场通信），以及强制模式页的挑战码流程（管理动作，不在锁定屏上）。
### 3.8 延迟释放

- 申请由界面发起（本人），**批准/否决只能经管理管道**（管理员/搭子掌握管理员密码的机器）。
- 默认等待 7 天（可配 7~14），期间每天发一次提醒（`meta.release.reminder_day` 保证每天只发一次）。
- 到期未否决 → 自动释放（`AutoReleased`）+ 解武装 + 通知。
- 理由与决定备注都写进会话记录与通知，可审计。

### 3.9 界面二进制

- 发布时生成 `StudyLock.App.exe.sha256` 清单（`build-release.ps1` / `install.ps1`），
  每行 `小写HEX 文件名`，同时覆盖 `StudyLock.App.exe` 与 `StudyLock.App.dll`（代码在 dll 里）。
- 看门狗拉起前用 `AppBinaryVerifier.Verify` 逐条比对；缺失、格式错、哈希不符都拒绝并记
  `AppBinaryMismatch`（错误串含"哈希"，引擎据此识别）。
- 局限：清单文件本身也可被管理员替换；这只挡"随手换个 exe/dll"。

### 3.10 开发锁定（`--dev-arm`）的边界

`--dev-arm` 让开发机在不安装服务的情况下体验完整锁定。它本身就是一个"不需要管理员的武装入口"，
所以必须被限制在开发构建里，且不能接触正式数据：

| 约束 | 实现 |
| --- | --- |
| 编译期存在 | `GuardEngine.DevArm` 与 Service 参数处理都在 `#if DEBUG` 内；Release 版本遇到该参数直接返回 2 |
| 时间有界 | 单调时钟截止点（1~30 分钟，默认 5），`Tick()` 到点撤防；不依赖墙钟 |
| 崩溃自愈 | `meta.dev.arm_marker` 持久化；下次 `Start()` 发现遗留标记立即撤防，不出违约、不锁死 |
| 正常退出撤防 | `Dispose()` 先撤防再关库 |
| 数据隔离 | 只接受 `--console` + 显式 `--data`；拒绝 `%ProgramData%\StudyLock`、`Program Files`、Windows 服务宿主 |
| 时间窗 | 武装时临时改成全天，撤防时恢复原 `schedule` |

它**不**提供任何额外的绕过能力：正式安装的服务版本不识别这个参数，
而没有管理员权限的普通用户本来就无法启动服务或写 `meta`（ACL）。

---

## 4. 残存风险（Residual Risks）

| 风险 | 影响 | 缓解 |
| --- | --- | --- |
| 管理员停服务 / 卸载 | 锁定消失 | 卸载需管理员；重装保留数据；`-RemoveData` 才删记录。**接受** |
| 安全模式（服务不启动） | 锁定消失 | 无（家庭版无法阻止）。**接受** |
| `Ctrl+Alt+Del` / 任务管理器 | 可结束界面进程 | 看门狗 3 秒拉起 + 记违约；`DisableTaskMgr` 策略（可被管理员改回） |
| 注销/切换用户 | 界面消失 | 服务继续锁定；下次登录重新拉起；记 `AppKilled` |
| 改系统时间到总到期日之后 | 硬锁提前解除 | 总到期日只是安全阀，不是密码学保证。**接受** |
| 数据库损坏 | 无法恢复进度 | 备份 `guard.db`；管理员 `lock off` 重来 |
| DPAPI 同机可解密 | 若 ACL 被放宽，可伪造签名 | 安装脚本强制 ACL；`status` 显示数据目录，便于核查 |
| 网络时间被中间人污染 | 时钟判断被误导 | TLS 证书校验 + 多源 + 与墙钟 15 分钟偏差阈值；离线时纯单调时钟 |

---

## 5. 部署建议（按强度从高到低）

1. **标准用户日常使用 + 管理员密码交给搭子**：这是唯一能真正挡住"懂电脑的自己"的配置。
   本软件的服务、数据目录、管理工具都按这个前提设计。
2. **自己留管理员密码，但接受留痕**：至少每次绕路都有违约记录和通知，搭子会知道。
3. **本机守护**（服务不可用时的降级）：规则与服务版相同（严格测试、违约、放弃冷静期），但没有后台看门狗、数据目录 ACL 和跨账号保护，所以界面上标"本机守护"。训练模式已取消。

配套加固：

```powershell
# 安装时顺手禁用任务管理器（HKCU 策略，家庭版有效）
powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -HardenTaskManager

# 确认数据目录 ACL 只有 SYSTEM 与 Administrators
icacls "C:\ProgramData\StudyLock"

# 确认服务账户与启动类型
sc qc StudyLockGuard
```

---

## 6. 事件响应

| 场景 | 处理 |
| --- | --- |
| 忘记自己在锁定，需要立刻用电脑 | 用监督人预先给的一次性解锁码（`SLK1`），或管理员 `lock off`（会留记录） |
| 搭子联系不上 | 等待延迟释放到期；或管理员 `lock off` |
| 私钥丢失 | 无法再用旧私钥；重新 `keygen` + `publish --key` 登记新公钥（需管理员） |
| 想彻底重来 | `uninstall.ps1 -RemoveData -RemoveInstallDir`，再重新安装 |
| 界面起不来 | `StudyLock.Admin.exe status` 看 `lastError`；确认 `StudyLock.App.exe.sha256` 与文件一致 |
| 时钟异常告警刷屏 | 检查系统时间/时区；确认网络可达；违约记录只记一次每 30 分钟 |

---

## 7. 密码学用料

| 用途 | 算法 | 密钥/长度 | 存储 |
| --- | --- | --- | --- |
| 会话状态完整性 | HMAC-SHA256 | 32 字节随机 | `guard.key`，DPAPI(LocalMachine) 加密 |
| 监督人签名 | ECDSA P-256 + SHA-256 | 私钥 32 字节标量 | 监督人侧私钥（PKCS#8 PEM，只在浏览器/本机） |
| 监督人验签 | 同上 | 公钥 | 登记进 `forced.keys` 的 SubjectPublicKeyInfo PEM（兼容旧版 `buddy-public.pem`） |
| 挑战码 nonce | `RandomNumberGenerator` | 10 字节 | 仅存于会话行，一次性 |
| 词库/配置 | 明文 JSON/CSV | — | ACL 保护 |

> 这些原语来自 .NET 的 `System.Security.Cryptography`，没有自创密码学。
> 挑战码是**给人手抄的**，不是机密：它的安全性来自"只有搭子能签名"，不是来自不可预测性。
---

## 8. 强制模式（v4）的信任边界

v4 把"谁能改规矩"从"管理员"扩展到"监督人 + 发布者"，因此多了几个必须说清楚的边界。

### 8.1 私钥只在监督人手里

- 网页 `web/invite.html` 用浏览器 `crypto.subtle.generateKey` 在本机生成 P-256 密钥对，**私钥从不上传**，只让监督人下载成 `studylock-private.pem`。
- 确认码 `SLC1` 是"公钥 + 对邀请的签名"，App 把它交给服务登记。服务只保存公钥，无法伪造签名。
- 解锁应答码 `SLU1` 由监督人用私钥对挑战码签名；服务验签通过才解除锁定，并记一次违约。
- 私钥丢了：只能重新邀请、重新登记；旧私钥签的任何东西都不再被接受。

### 8.2 服务端只验签，不信 App

- 任务包、确认码、应答码全部在 **Engine/服务进程**里验签；App 只负责显示和转发。
- 因此改 App 的界面代码、直接发管道消息都绕不过去：`task.import` / `forced.close.submit` 的入参必须先过 `TaskCodec.Verify` / `EcdsaKeys.VerifyPayload`。
- 发布者角色只在"发布任务"上有效：`ImportTask` 接受发布者的签名，但 `SubmitEmergency` / `SubmitCloseResponse` 只接受**监督人**公钥的签名，发布者签的应答码会被拒（`signature_invalid`），不会解锁。

### 8.3 设备绑定与回放

- 每个数据目录有一个 `device.id`（GUID，存 meta），任务包里的 `device` 必须与它相等，否则 `device_mismatch`。
- 任务包带 `version`：同一签发者的新包版本必须**严格大于**已收到的最大版本，否则 `task_replay`；旧包不能回放覆盖新包。
- 任务包有 `validFrom` / `validTo`：未生效或已过期都会被拒。

### 8.4 只许变严

- 强制模式必须填"结束日期"（总到期日），到期自动停用。
- 武装后自设目标只能升不能降：`SetSelfGoal` 会与"当前生效的强制目标"比较，任何一项更低就 `goal_reduced`。
- 结束日期只能往后延，提前结束需要监督人签名（`SLU1` 应答码）。

### 8.5 静态网页本身的风险

- 三个页面（`web/invite.html`、`web/unlock.html`、`web/publish.html`）是纯静态、零第三方脚本、无网络请求，可以 `file://` 打开，也可以托管在 GitHub Pages / Cloudflare Pages。
- 但网页运行在监督人的浏览器里：**恶意扩展、被篡改的托管、被替换的本地文件**都能偷走私钥。防护方式是固定的发布版本 + 只从可信位置打开 + 必要时离线使用。
- 私钥 PEM 文件是明文：拷走即可签名。建议放在加密盘或至少不要留在下载目录。

### 8.6 仍然防不住的事

| 手段 | 结果 |
| --- | --- |
| 管理员权限 / 安全模式 | 可停服务、改数据、卸载 |
| 直接结束 `StudyLock.Service` 进程 | 解锁直到服务恢复（但会留违约记录） |
| 系统时间 + 断网 | 单调计时仍生效，倒计时不会缩短；校时失败会记录 |
| 改 `guardsettings.json` | 需 ACL 权限；改完重启会按新配置执行 |
| 更换 Windows 账号 | 数据在 `%ProgramData%`，仍按整机判定 |
| 物理接触（PE、拆盘、BIOS 改启动） | 需要 BIOS 密码 + BitLocker 才能防；见 README 的"系统层"章节 |

> 一句话：v4 让"提前解锁"必须经过另一个人的私钥，而不是经过本人的自制力；它不防管理员和物理接触。
