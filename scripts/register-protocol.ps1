#requires -Version 5.1
<#
.SYNOPSIS
    注册/注销 studylock:// 链接协议，让邀请链接和任务包链接可以直接点开。

.DESCRIPTION
    Windows 不会自动认识 studylock://，必须先在注册表里登记一个处理程序。
    本脚本默认写到 HKCU（当前用户，不需要管理员）；如果用管理员运行，则写到 HKLM（整机生效）。

    点开链接后的行为：
      studylock://invite?code=SLI1...  -> 打开学习界面 → 强制模式页 → 确认码已填好
      studylock://task?code=SLT1...    -> 打开学习界面 → 强制模式页 → 任务码已填好
      如果界面已经开着，链接里的码会被复制到剪贴板，并弹窗提示粘贴位置。

.PARAMETER AppPath
    StudyLock.App.exe 的路径。默认自动找 dist\StudyLock\StudyLock.App.exe，再退回 Debug 输出。

.PARAMETER Unregister
    删除协议登记。

.PARAMETER CurrentUser
    仅对当前用户登记或注销链接协议。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\register-protocol.ps1
    powershell -ExecutionPolicy Bypass -File scripts\register-protocol.ps1 -Unregister
#>
[CmdletBinding()]
param(
    [string]$AppPath,
    [switch]$Unregister,
    [switch]$CurrentUser
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$scheme = 'studylock'

function Test-Elevated {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

$elevated = Test-Elevated
$base = if ($elevated -and !$CurrentUser) { 'HKLM:\Software\Classes' } else { 'HKCU:\Software\Classes' }
$key = Join-Path $base $scheme

if ($Unregister) {
    if (Test-Path -LiteralPath $key) {
        Remove-Item -LiteralPath $key -Recurse -Force
        Write-Host "已注销 ${scheme}://（$base）" -ForegroundColor Yellow
    }
    else {
        Write-Host "没有找到 ${scheme}:// 的登记（$base），无需注销。" -ForegroundColor DarkGray
    }
    return
}

if (-not $AppPath) {
    $candidates = @(
        (Join-Path $root 'dist\StudyLock\StudyLock.App.exe'),
        (Join-Path $root 'src\StudyLock.App\bin\Debug\net10.0-windows\StudyLock.App.exe'),
        (Join-Path $root 'src\StudyLock.App\bin\Release\net10.0-windows\win-x64\StudyLock.App.exe')
    )
    $AppPath = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}

if (-not $AppPath -or -not (Test-Path -LiteralPath $AppPath)) {
    throw "找不到 StudyLock.App.exe。请先用 scripts\build-release.ps1 发布，或显式传 -AppPath。"
}

$AppPath = (Resolve-Path -LiteralPath $AppPath).Path

New-Item -Path $key -Force | Out-Null
New-ItemProperty -Path $key -Name '(Default)' -Value 'URL:StudyLock 邀请/任务包链接' -PropertyType String -Force | Out-Null
New-ItemProperty -Path $key -Name 'URL Protocol' -Value '' -PropertyType String -Force | Out-Null

$iconKey = Join-Path $key 'DefaultIcon'
New-Item -Path $iconKey -Force | Out-Null
New-ItemProperty -Path $iconKey -Name '(Default)' -Value "$AppPath,0" -PropertyType String -Force | Out-Null

$commandKey = Join-Path $key 'shell\open\command'
New-Item -Path $commandKey -Force | Out-Null
$command = '"' + $AppPath + '" "%1"'
New-ItemProperty -Path $commandKey -Name '(Default)' -Value $command -PropertyType String -Force | Out-Null

Write-Host "${scheme}:// 已登记到 $base" -ForegroundColor Green
Write-Host "  处理程序：$AppPath"
Write-Host "  试一下：Start-Process '$scheme`://invite?code=SLI1.xxx.yyy'"
Write-Host '  卸载时记得跑 -Unregister，或直接用 scripts\uninstall.ps1。'
