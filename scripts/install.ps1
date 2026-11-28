#requires -Version 5.1
<#
.SYNOPSIS
    安装 StudyLock 学习锁定：注册守卫服务、收紧数据目录权限、可选加固任务管理器。

.DESCRIPTION
    必须以管理员身份运行（管理工具与安装脚本都需要 UAC 提升）。

    安装内容：
      1. 把 dist\StudyLock 下的程序复制到安装目录；
      2. 注册 Windows 服务 StudyLockGuard（LocalSystem、自动启动、失败自动重启）；
      3. 把数据目录的 ACL 收紧为 SYSTEM + Administrators（标准用户不可读、不可改）；
      4. 为学习界面生成 SHA256 校验文件，服务看门狗拉起前会核对；
      5. 可选：禁用当前用户的任务管理器（家庭版没有组策略编辑器，直接写注册表策略键）。

.PARAMETER SourceDir
    发布产物目录，默认 <仓库>\dist\StudyLock。

.PARAMETER InstallDir
    安装目录，默认 C:\Program Files\StudyLock。

.PARAMETER HardenTaskManager
    同时禁用任务管理器（写入 HKCU 策略键，卸载脚本会恢复）。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -HardenTaskManager
#>
[CmdletBinding()]
param(
    [string]$SourceDir = (Join-Path (Split-Path -Parent $PSScriptRoot) 'dist\StudyLock'),
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'StudyLock'),
    [switch]$HardenTaskManager
)

$ErrorActionPreference = 'Stop'
$serviceName = 'StudyLockGuard'
$serviceExe = 'StudyLock.Service.exe'
$appExe = 'StudyLock.App.exe'

function Assert-Elevated {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw '本脚本必须以管理员身份运行（右键 → 以管理员身份运行 PowerShell）。'
    }
}

Assert-Elevated

if (-not (Test-Path -LiteralPath (Join-Path $SourceDir $serviceExe))) {
    throw "找不到 $SourceDir\$serviceExe。请先运行 scripts\build-release.ps1 生成发布产物。"
}

Write-Host "==> 停止并移除旧服务（如果存在）" -ForegroundColor Cyan
$existing = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
if ($existing) {
    if ($existing.Status -ne 'Stopped') {
        Stop-Service -Name $serviceName -Force
        $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(20))
    }

    & sc.exe delete $serviceName | Out-Null
    Start-Sleep -Seconds 1
}

Write-Host "==> 复制程序到 $InstallDir" -ForegroundColor Cyan
New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
Copy-Item -Path (Join-Path $SourceDir '*') -Destination $InstallDir -Recurse -Force

Write-Host '==> 生成学习界面哈希清单（exe + dll，服务拉起前核对）' -ForegroundColor Cyan
$appPath = Join-Path $InstallDir $appExe
$appDllPath = Join-Path $InstallDir 'StudyLock.App.dll'
if (Test-Path -LiteralPath $appPath) {
    $manifestLines = @()
    foreach ($file in @($appPath, $appDllPath)) {
        if (Test-Path -LiteralPath $file) {
            $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
            $manifestLines += "$hash  $(Split-Path -Leaf $file)"
            Write-Host "    $(Split-Path -Leaf $file) SHA256 = $hash"
        }
    }
    Set-Content -LiteralPath ($appPath + '.sha256') -Value $manifestLines -Encoding ASCII
}

Write-Host '==> 收紧数据目录权限（SYSTEM + Administrators）' -ForegroundColor Cyan
$dataDir = Join-Path $env:ProgramData 'StudyLock'
foreach ($sub in @('', 'decks', 'published', 'logs', 'releases')) {
    $path = if ($sub) { Join-Path $dataDir $sub } else { $dataDir }
    New-Item -ItemType Directory -Path $path -Force | Out-Null
    # 关闭继承并只保留 SYSTEM / Administrators，标准用户无法读取状态库、密钥与词库。
    & icacls.exe $path /inheritance:r | Out-Null
    & icacls.exe $path /grant:r 'SYSTEM:(OI)(CI)F' 'BUILTIN\Administrators:(OI)(CI)F' | Out-Null
}

Write-Host '==> 注册并启动服务' -ForegroundColor Cyan
$binary = '"' + (Join-Path $InstallDir $serviceExe) + '"'
& sc.exe create $serviceName binPath= $binary start= auto DisplayName= 'StudyLock 学习锁定 守卫服务' | Out-Null
& sc.exe description $serviceName '负责保存学习状态、判定契约完成、看门狗与延迟释放。请勿手动停止。' | Out-Null
& sc.exe failure $serviceName reset= 86400 actions= restart/5000/restart/15000/restart/60000 | Out-Null
Start-Service -Name $serviceName

Write-Host '==> 注册 studylock:// 链接协议（HKLM，整机生效）' -ForegroundColor Cyan
$protocolScript = Join-Path $PSScriptRoot 'register-protocol.ps1'
$installedApp = Join-Path $InstallDir 'StudyLock.App.exe'
if (Test-Path -LiteralPath $protocolScript) {
    & $protocolScript -AppPath $installedApp
} else {
    Write-Warning '    找不到 register-protocol.ps1，跳过协议登记。'
}
$svc = Get-Service -Name $serviceName
$svc.WaitForStatus('Running', [TimeSpan]::FromSeconds(20))
Write-Host "    服务状态：$($svc.Status)"

if ($HardenTaskManager) {
    Write-Host '==> 禁用任务管理器（当前用户）' -ForegroundColor Yellow
    $policyKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Policies\System'
    New-Item -Path $policyKey -Force | Out-Null
    Set-ItemProperty -Path $policyKey -Name DisableTaskMgr -Value 1 -Type DWord
    Write-Host '    已写入 DisableTaskMgr=1；需要时可运行 uninstall.ps1 恢复。'
}

Write-Host ''
Write-Host '安装完成。' -ForegroundColor Green
Write-Host '  学习界面：开始菜单里的 StudyLock，或直接运行 ' -NoNewline
Write-Host (Join-Path $InstallDir $appExe)
Write-Host '  管理工具：右键以管理员身份运行 ' -NoNewline
Write-Host (Join-Path $InstallDir 'StudyLock.Admin.exe')
Write-Host '  查看状态：StudyLock.Admin.exe status'
Write-Host '  首次使用：先在学习界面里建立一次契约；此后到时间窗会自动锁定。'