#requires -Version 5.1
<#
.SYNOPSIS
    开发调试：前台启动守卫服务（控制台模式）+ 学习界面，按 Ctrl+C 结束。

.DESCRIPTION
    不需要管理员权限，也不会锁屏：
      * 服务用 --console 运行，数据放在 .dev-data（不影响正式数据）；
      * 学习界面连这个控制台服务，规则与服务版一致；没武装的时候不会锁屏。
    想测试"真正锁定"的效果，请用 scripts\dev-lock.ps1，或装服务后武装。

.PARAMETER NoApp
    只启动服务，不打开界面。

.PARAMETER ResetData
    启动前删除 .dev-data，从干净状态开始。
#>
[CmdletBinding()]
param(
    [switch]$NoApp,
    [switch]$ResetData
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dataDir = Join-Path $root '.dev-data'
$serviceExe = Join-Path $root 'src\StudyLock.Service\bin\Debug\net10.0-windows\StudyLock.Service.exe'
$appExe = Join-Path $root 'src\StudyLock.App\bin\Debug\net10.0-windows\StudyLock.App.exe'

if (-not (Test-Path -LiteralPath $serviceExe)) {
    throw "找不到 $serviceExe，请先执行：dotnet build StudyLock.sln"
}

if ($ResetData -and (Test-Path -LiteralPath $dataDir)) {
    Remove-Item -LiteralPath $dataDir -Recurse -Force
}

Write-Host "==> 启动守卫服务（控制台模式，数据目录 $dataDir）" -ForegroundColor Cyan
$service = Start-Process -FilePath $serviceExe -ArgumentList "--console --data `"$dataDir`"" -PassThru
Write-Host "    PID $($service.Id)；等它创建命名管道……"
Start-Sleep -Seconds 2

try {
    if (-not $NoApp) {
        Write-Host '==> 启动学习界面' -ForegroundColor Cyan
        $app = Start-Process -FilePath $appExe -PassThru
        Write-Host "    PID $($app.Id)"
    }

    Write-Host ''
    Write-Host '服务正在运行，Ctrl+C 结束并关闭服务。' -ForegroundColor Green
    while (-not $service.HasExited) {
        Start-Sleep -Seconds 1
    }

    Write-Host '服务已退出。' -ForegroundColor Yellow
}
finally {
    if (-not $service.HasExited) {
        Stop-Process -Id $service.Id -Force
    }
}