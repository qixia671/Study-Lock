# StudyLock · 背词锁

StudyLock 是一款 Windows 英语背词工具，用于自愿执行每天的学习计划。它把新词和到期复习词排入同一轮任务，并用词义或拼写测试检查学习结果。强制模式在点击开始学习或开始加练时启动全屏锁定。

[运行程序](#运行程序) · [日常学习](#日常学习) · [强制模式](#强制模式) · [从源码构建](#从源码构建)

## 运行程序

**推荐安装版。** 在 Windows 10 或 11 x64 上双击 `Setup.exe` 并确认管理员权限。可以使用默认目录，也可以输入或浏览选择本机 NTFS 磁盘上的专用安装文件夹，例如 `D:\StudyLock`。点击「安装」后，安装器会启动守卫服务、设置开机自启。安装包已包含运行时，安装后在开始菜单打开 StudyLock。

升级时会默认使用当前安装目录。改选目录会更新服务和开始菜单快捷方式，保留原目录和学习数据。守卫服务以系统权限运行，安装器会检查所选路径及其上级目录的权限。

**使用 ZIP 便携版**

1. 安装 **.NET 10 桌面运行时（x64）**，自包含版可跳过这一步。[微软官方下载](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)
2. 如果仓库已发布 Windows ZIP，从 **Releases** 下载并解压整个目录。也可以在本地执行下文的构建命令。
3. 双击 `StudyLock.App.exe`，保留同目录的 DLL 和其他文件。首次打开可以直接开始学习，也可以登记监督人开启强制模式。未安装 Windows 守卫服务时，应用会显示「本机守护」。

## 日常学习

1. 在「词库」选择四级、六级、托福雅思等内置词库，或导入自己的 `.txt`、`.csv`、`.json`。导入的词库可以删除，内置词库会保留。
2. 在「设置 → 学习与测试」调整每日新词量和单次锁定上限，并选择背词顺序及测试模式。默认每天学习 30 个新词，按词库顺序出词。乱序模式会从所选词库的全部未学词中随机抽取每日新词，开始后保留当天的词单。测试可选**看单词选释义**或**看释义拼单词**。
3. 在「今日」学习当日新词和全部到期复习词。复习间隔依次为 **1、2、4、7、15、30 天**。例如第一天学习 30 个新词，第二天安排 30 个新词和昨天到期的 30 个词。
4. 背完后进入严格测试。每题 20 秒，基础通过线为 90%，学习契约可以要求更高的正确率。未通过时，先复习答错的词再重测。

任务完成后，「今日」页还提供两个入口。

| 入口 | 学习内容 | 锁定规则 |
| --- | --- | --- |
| 再次复习 | 重练当天任务的原词 | 可自由退出 |
| 加练新词 | 自选数量，继续学习当前词库的新词 | 开启强制模式时锁定本轮，通过测试后解锁 |

加练学过的新词会进入后续复习计划。「进度」按当前词库显示总词数、完成 30 天间隔复习的已掌握词数，以及最近七天的学习词数和有效学习时间。同一个词在同一天只计一次。

### 导入 TXT 词库

在「词库」页选择文件并确认预览。TXT 每行写一个英文词及其释义，推荐用 Tab 分隔。支持 UTF-8、GB18030，以及按 Tab 分隔的 COCA 四列词表（单词、音标、释义、排名）。

```text
abandon	放弃
take off	起飞
```

CSV 和 JSON 的字段示例见[示例词库目录](samples/)。

## 强制模式

1. 在「强制模式」页点击「生成监督人邀请」，把邀请码和邀请网页链接发给对方。
2. 监督人在浏览器中打开 `invite.html`，粘贴邀请码，生成密钥并把确认码发回给你。私钥由监督人自行保存。
3. 在应用中粘贴确认码并点击「登记公钥」。登记首位监督人后，强制模式自动开启。

开启后，点击「开始学习」或「开始加练」会立即锁定。每轮结束后回到可自由操作的界面，下一轮由用户主动开始。单次锁定仍受会话时限保护。

提前关闭需要监督人签名。在「申请关闭强制模式」里生成挑战码，由监督人在 `unlock.html` 签名后返回应答码。监督人也可以在同一网页的「一次性解锁码」区域直接导入私钥并提前签发，供对方在锁定界面使用。需要签发任务包或一次性解锁码时，在应用的「强制模式」页点击「复制设备标识」。

监督人或发布者也可以签发任务包，在「强制模式」页导入。每日词数、正确率和有效学习时长分别按适用目标中的更高值执行。

### 监督人网页

监督人只需要浏览器。将完整的 `web/` 目录托管到可信的 HTTPS 静态站点后，把网页地址发给对方。页面在浏览器本地生成密钥和签名，应用登记的是公钥。[网页操作与协议说明](web/README.md) · [GitHub Pages 说明](https://docs.github.com/en/pages/getting-started-with-github-pages/what-is-github-pages)

| 页面 | 用途 |
| --- | --- |
| `invite.html` | 响应邀请，生成密钥和确认码 |
| `unlock.html` | 签名应答码或一次性解锁码 |
| `publish.html` | 签发任务包 |
| `revoke.html` | 用自己的私钥签发解除登记码 |

本地预览时，可在仓库根目录运行 `python -m http.server 8080 --directory web`，然后打开 `http://localhost:8080/`。

## 从源码构建

在 Windows 上安装 **.NET 10 SDK**，然后在仓库根目录运行以下命令。[微软官方下载](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

```powershell
dotnet build StudyLock.sln
dotnet test src\StudyLock.Tests\StudyLock.Tests.csproj
dotnet run --project src\StudyLock.App
```

生成带守卫服务的单文件安装包 `dist\Setup.exe`。

```powershell
powershell -ExecutionPolicy Bypass -File scripts\build-setup.ps1
```

也可以生成便携版 Windows 发布目录。

```powershell
powershell -ExecutionPolicy Bypass -File scripts\build-release.ps1
```

产物在 `dist\StudyLock`。默认包依赖 .NET 10 桌面运行时，可用 `-SelfContained` 将运行时一起打包。上传到 GitHub Releases 时，将完整发布目录打成 ZIP。[GitHub Releases 说明](https://docs.github.com/en/repositories/releasing-projects-on-github/managing-releases-in-a-repository)

<details>
<summary>安装或卸载 Windows 守卫服务</summary>

先生成上面的发布目录，再从仓库根目录打开管理员 PowerShell。安装会注册 Windows 服务、设置数据目录权限，并生成界面文件完整性清单。安装完成后，可从「强制模式」页决定是否开启学习锁定。

```powershell
powershell -ExecutionPolicy Bypass -File scripts\install.ps1
```

卸载服务的命令如下。默认保留学习数据，`-RemoveData` 会删除学习记录。

```powershell
powershell -ExecutionPolicy Bypass -File scripts\uninstall.ps1
```

通过 `Setup.exe` 安装时，也可以从管理员 PowerShell 执行安装目录下的 `scripts\uninstall.ps1`。使用 `-RemoveInstallDir` 可同时移除当前安装目录的程序文件。

服务默认使用 `%ProgramData%\StudyLock`。普通用户在本机守护模式下通常使用 `%LOCALAPPDATA%\StudyLock`。`StudyLock.Admin.exe --help` 可查看管理命令，配置示例见 [guardsettings.sample.json](samples/guardsettings.sample.json)。

</details>

## 项目结构

| 目录 | 内容 |
| --- | --- |
| `src/StudyLock.App` | WPF 学习界面 |
| `src/StudyLock.Core`、`src/StudyLock.Engine` | 学习规则、复习排程、契约与 SQLite 存储 |
| `src/StudyLock.Service`、`src/StudyLock.Admin`、`src/StudyLock.Signer` | Windows 守卫服务、管理工具与离线签名工具 |
| `src/StudyLock.Tests` | xUnit 自动测试 |
| `web/`、`scripts/`、`samples/` | 静态签名网页、构建和安装脚本、示例词库和配置 |

本机守护适合个人使用。安装守卫服务后，系统可在锁定会话中恢复学习界面，并提供数据目录权限保护和锁定会话恢复。Windows 管理员仍然拥有系统管理权限。详细的部署与验收记录见[安全模型](docs/security.md)和[测试与验收记录](docs/acceptance.md)。

## 词表与分发

当前仓库未标注源码许可证，也未附三份内置 COCA 词表的再分发许可。词表会随程序打包，公开源码或 Windows 发布包前请核对相应授权。
