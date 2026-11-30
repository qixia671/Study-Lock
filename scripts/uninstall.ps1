#requires -Version 5.1
<#
.SYNOPSIS
    卸载 StudyLock：停止并删除守卫服务，恢复任务管理器策略，可选删除程序与数据。

.DESCRIPTION
    必须以管理员身份运行。默认保留数据目录（学习记录），加 -RemoveData 才会删除；
    删除数据意味着"违约记录 / 已掌握单词 / 延迟释放状态"全部丢失，请谨慎。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\uninstall.ps1
    powershell -ExecutionPolicy Bypass -File scripts\uninstall.ps1 -RemoveData -RemoveInstallDir
#>
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'StudyLock'),
    [switch]$RemoveData,
    [switch]$RemoveInstallDir
)

$ErrorActionPreference = 'Stop'
$serviceName = 'StudyLockGuard'

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw '本脚本必须以管理员身份运行。'
}

if (!$PSBoundParameters.ContainsKey('InstallDir')) {
    $serviceKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$serviceName"
    $imagePath = (Get-ItemProperty -LiteralPath $serviceKey -Name ImagePath -ErrorAction SilentlyContinue).ImagePath
    if ($imagePath -match '^\s*"?([A-Za-z]:\\[^"]+\\StudyLock\.Service\.exe)"?\s*$') {
        $InstallDir = [IO.Path]::GetDirectoryName($matches[1])
    } else {
        $scriptInstallDir = Split-Path -Parent $PSScriptRoot
        if (Test-Path -LiteralPath (Join-Path $scriptInstallDir 'StudyLock.Service.exe') -PathType Leaf) {
            $InstallDir = $scriptInstallDir
        }
    }
}
$InstallDir = [IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
if ($RemoveInstallDir -and (Test-Path -LiteralPath $InstallDir)) {
    foreach ($name in @('StudyLock.Service.exe', 'StudyLock.App.exe')) {
        if (!(Test-Path -LiteralPath (Join-Path $InstallDir $name) -PathType Leaf)) {
            throw "安装目录缺少 $name，已取消删除：$InstallDir"
        }
    }
    $parent = Get-Item -LiteralPath $InstallDir -Force
    while ($parent) {
        if ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "不能删除通过链接或挂载点访问的安装目录：$InstallDir"
        }
        $parent = $parent.Parent
    }
    if (Get-ChildItem -LiteralPath $InstallDir -Recurse -Force -Attributes ReparsePoint) {
        throw "安装目录中含有链接或挂载点，已取消删除：$InstallDir"
    }
}

Write-Host '==> 停止服务' -ForegroundColor Cyan
$svc = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
if ($svc) {
    if ($svc.Status -ne 'Stopped') {
        Stop-Service -Name $serviceName -Force
        $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(20))
    }

    & sc.exe delete $serviceName | Out-Null
    Write-Host '    服务已删除。'
}
else {
    Write-Host '    服务未安装，跳过。'
}

Write-Host '==> 结束残留的学习界面进程' -ForegroundColor Cyan
Get-Process -Name 'StudyLock.App' -ErrorAction SilentlyContinue | ForEach-Object {
    if ($_.Path -and $_.Path.StartsWith("$InstallDir\", [StringComparison]::OrdinalIgnoreCase)) {
        Stop-Process -Id $_.Id -Force
        Write-Host "    已结束进程 $($_.Id)"
    }
}

Write-Host '==> 注销 studylock:// 链接协议' -ForegroundColor Cyan
$protocolScript = Join-Path $PSScriptRoot 'register-protocol.ps1'
if (Test-Path -LiteralPath $protocolScript) {
    try { & $protocolScript -Unregister } catch { Write-Warning "    注销失败：$($_.Exception.Message)" }
    try { & $protocolScript -Unregister -CurrentUser } catch { Write-Warning "    注销当前用户登记失败：$($_.Exception.Message)" }
}
else {
    foreach ($hive in @('HKLM:\Software\Classes\studylock', 'HKCU:\Software\Classes\studylock')) {
        if (Test-Path -LiteralPath $hive) { Remove-Item -LiteralPath $hive -Recurse -Force -ErrorAction SilentlyContinue }
    }
    Write-Host '    已直接清理注册表键。'
}
Write-Host '==> 恢复任务管理器策略' -ForegroundColor Cyan
$policyKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Policies\System'
if (Test-Path -LiteralPath $policyKey) {
    $current = Get-ItemProperty -Path $policyKey -Name DisableTaskMgr -ErrorAction SilentlyContinue
    if ($null -ne $current) {
        Remove-ItemProperty -Path $policyKey -Name DisableTaskMgr -ErrorAction SilentlyContinue
        Write-Host '    DisableTaskMgr 已移除。'
    }
}

$programs = [Environment]::GetFolderPath([Environment+SpecialFolder]::CommonPrograms)
if ($programs) {
    $shortcut = Join-Path $programs 'StudyLock.lnk'
    if (Test-Path -LiteralPath $shortcut) { Remove-Item -LiteralPath $shortcut }
}

if ($RemoveInstallDir) {
    Write-Host "==> 删除安装目录 $InstallDir" -ForegroundColor Yellow
    if (Test-Path -LiteralPath $InstallDir) {
        Remove-Item -LiteralPath $InstallDir -Recurse -Force
    }
}

if ($RemoveData) {
    $dataDir = Join-Path $env:ProgramData 'StudyLock'
    Write-Host "==> 删除数据目录 $dataDir（学习记录与违约记录将一并丢失）" -ForegroundColor Yellow
    if (Test-Path -LiteralPath $dataDir) {
        Remove-Item -LiteralPath $dataDir -Recurse -Force
    }
}

Write-Host ''
Write-Host '卸载完成。' -ForegroundColor Green
Write-Host '  提醒：如果之前为搭子生成过密钥对，私钥（buddy-private.pem）不在本机保留策略内，请自行销毁。'
