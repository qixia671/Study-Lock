#requires -Version 5.1
<#
.SYNOPSIS
    开发用：在**不安装服务**的情况下，用 --dev-arm 临时体验完整锁定界面。

.DESCRIPTION
    这是开发构建专用的快捷方式，只在本机 Debug 构建 + 独立数据目录下有效：
      * 服务用 --console 前台运行，数据放在 .dev-lock-data（绝不碰 ProgramData）；
      * 自动把时间窗改成全天、创建默认契约，并由服务拉起学习界面；
      * 到点自动解除武装、结束会话，界面自行解锁；默认 5 分钟。
      * 逃生：Ctrl+C 停掉控制台服务，或 Ctrl+Alt+Del 打开任务管理器结束 StudyLock.Service。

    正式锁定（装服务、管理员武装、标准账号下无法停服务）请走 scripts/install.ps1 与
    StudyLock.Admin.exe lock on，不要用这个脚本。

.PARAMETER Minutes
    自动解除前的分钟数，1~30，默认 5。

.PARAMETER NoApp
    不拉起学习界面，只验证"武装→到点自动解除"的账本行为（不会全屏）。

.PARAMETER KeepData
    保留上一次的 .dev-lock-data（默认每次从干净状态开始）。
#>
[CmdletBinding()]
param(
    [ValidateRange(1, 30)]
    [int]$Minutes = 5,
    [switch]$NoApp,
    [switch]$KeepData
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dataDir = Join-Path $root '.dev-lock-data'
$serviceExe = Join-Path $root 'src\StudyLock.Service\bin\Debug\net10.0-windows\StudyLock.Service.exe'
$appExe = Join-Path $root 'src\StudyLock.App\bin\Debug\net10.0-windows\StudyLock.App.exe'

if (-not (Test-Path -LiteralPath $serviceExe)) {
    throw "找不到 $serviceExe，请先执行：dotnet build StudyLock.sln"
}

if ($NoApp -and -not (Test-Path -LiteralPath $dataDir)) {
    New-Item -ItemType Directory -Path $dataDir -Force | Out-Null
}

# 清掉上一次没退干净的进程（只针对我们自己的开发输出目录，按路径精确匹配）。
Get-Process -Name 'StudyLock.Service', 'StudyLock.App' -ErrorAction SilentlyContinue | ForEach-Object {
    try {
        $file = $_.MainModule.FileName
    }
    catch {
        $file = $null
    }

    if ($file -and ($file.StartsWith($root, [StringComparison]::OrdinalIgnoreCase))) {
        Write-Host "==> 结束残留进程 $($_.ProcessName) (PID $($_.Id))" -ForegroundColor Yellow
        Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue
    }
}

if (-not $KeepData -and (Test-Path -LiteralPath $dataDir)) {
    Remove-Item -LiteralPath $dataDir -Recurse -Force
}

New-Item -ItemType Directory -Path $dataDir -Force | Out-Null

$settings = [ordered]@{
    tickSeconds           = 2
    startAppOnLock        = (-not $NoApp)
    allowTrainingMode     = $false
    appExecutableRelativePath = ($appExe)
    verifyAppBinary       = $false
    networkTimeSyncMinutes = 0
    schedule              = [ordered]@{
        enabled   = $true
        startTime = '00:00'
        endTime   = '23:59'
        days      = @(1, 2, 3, 4, 5, 6, 7)
    }
}
$json = $settings | ConvertTo-Json -Depth 5
[IO.File]::WriteAllText((Join-Path $dataDir 'guardsettings.json'), $json, (New-Object System.Text.UTF8Encoding($false)))

Write-Host "==> 启动守卫服务（Debug + --dev-arm，$Minutes 分钟后自动解除）" -ForegroundColor Cyan
$serviceArgs = "--console --data `"$dataDir`" --dev-arm --dev-arm-minutes $Minutes"
$service = Start-Process -FilePath $serviceExe -ArgumentList $serviceArgs -PassThru
Write-Host "    PID $($service.Id)"

try {
    Start-Sleep -Seconds 3
    if (-not $NoApp) {
        Write-Host '==> 学习界面应由服务自动拉起；如果没出现，请检查上面的控制台日志。' -ForegroundColor Cyan
    }

    Write-Host ''
    Write-Host '现在处于开发锁定状态。' -ForegroundColor Green
    Write-Host "  * $Minutes 分钟到点自动解除并解锁；" -ForegroundColor Gray
    Write-Host '  * 提前退出：在本窗口按 Ctrl+C，或任务管理器结束 StudyLock.Service；' -ForegroundColor Gray
    Write-Host "  * 数据目录：$dataDir" -ForegroundColor Gray
    Write-Host ''

    # 到点后服务会自动撤防；再多等几秒让界面完成解锁，然后由脚本收尾关闭服务。
    $deadline = (Get-Date).AddSeconds($Minutes * 60 + 8)
    while (-not $service.HasExited -and (Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 1
    }

    if (-not $service.HasExited) {
        Write-Host '到点自动解除完成，正在关闭开发服务……' -ForegroundColor Yellow
    }
}
finally {
    if (-not $service.HasExited) {
        Stop-Process -Id $service.Id -Force -ErrorAction SilentlyContinue
    }

    Get-Process -Name 'StudyLock.App' -ErrorAction SilentlyContinue | ForEach-Object {
        try {
            $file = $_.MainModule.FileName
        }
        catch {
            $file = $null
        }

        if ($file -and ($file.StartsWith($root, [StringComparison]::OrdinalIgnoreCase))) {
            Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue
        }
    }
}

Write-Host '开发锁定已结束。' -ForegroundColor Yellow