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
$trustedOwners = @(
    'S-1-5-18',
    'S-1-5-32-544',
    'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464' # TrustedInstaller
)

function Assert-Elevated {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw '本脚本必须以管理员身份运行（右键 → 以管理员身份运行 PowerShell）。'
    }
}

function Assert-ProtectedPath($item, [int]$risk, [switch]$IncludeInheritOnly) {
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "不能通过链接或挂载点安装：$($item.FullName)"
    }
    $acl = Get-Acl -LiteralPath $item.FullName
    $sidType = [Security.Principal.SecurityIdentifier]
    if ($acl.GetOwner($sidType).Value -notin $trustedOwners) {
        throw "此文件夹不受系统或管理员保护：$($item.FullName)。可尝试 D:\StudyLock 或默认目录。"
    }
    foreach ($rule in $acl.GetAccessRules($true, $true, $sidType)) {
        $inheritOnly = $rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly
        if ($inheritOnly -and (!$IncludeInheritOnly -or $rule.IdentityReference.Value -eq 'S-1-3-0')) {
            continue
        }
        if ($rule.AccessControlType -eq 'Allow' -and $rule.IdentityReference.Value -notin $trustedOwners -and
            ([int]$rule.FileSystemRights -band $risk)) {
            throw "此路径可被普通用户修改或替换：$($item.FullName)。可尝试 D:\StudyLock 或默认目录。"
        }
    }
}

function New-ProtectedDirectory([string]$path) {
    # 创建目录时即应用 ACL，确保 LocalSystem 服务的文件无法被普通用户替换。
    $acl = New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    $acl.SetOwner([Security.Principal.SecurityIdentifier]::new($trustedOwners[1]))
    foreach ($entry in @(@('S-1-5-18', 'FullControl'), @('S-1-5-32-544', 'FullControl'), @('S-1-5-32-545', 'ReadAndExecute'))) {
        $sid = [Security.Principal.SecurityIdentifier]::new($entry[0])
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            $sid, $entry[1], 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    }
    if ($PSVersionTable.PSEdition -eq 'Desktop') {
        [IO.Directory]::CreateDirectory($path, $acl) | Out-Null
    } else {
        [IO.FileSystemAclExtensions]::CreateDirectory($acl, $path) | Out-Null
    }
}

function Initialize-InstallDirectory([string]$path) {
    $root = [IO.Path]::GetPathRoot($path)
    $drive = [IO.DriveInfo]::new($root)
    if ($drive.DriveType -ne [IO.DriveType]::Fixed -or $drive.DriveFormat -ne 'NTFS') {
        throw '请选择本机固定 NTFS 磁盘上的文件夹。'
    }
    $directories = @($path)
    while ($directories[-1] -ne $root) {
        $directories += [IO.Path]::GetDirectoryName($directories[-1])
    }
    [Array]::Reverse($directories)

    $deleteOrChangeAcl = [int][Security.AccessControl.FileSystemRights]'DeleteSubdirectoriesAndFiles,ChangePermissions,TakeOwnership'
    $genericAll = 0x10000000
    $genericWrite = 0x40000000
    $replaceDirectory = $deleteOrChangeAcl -bor $genericAll -bor $genericWrite -bor
        [int][Security.AccessControl.FileSystemRights]'Delete,WriteAttributes'
    $modifyContents = $replaceDirectory -bor [int][Security.AccessControl.FileSystemRights]'WriteData,AppendData,WriteExtendedAttributes'
    # 磁盘根目录不能像普通目录那样重命名或移除。
    Assert-ProtectedPath (Get-Item -LiteralPath $root -Force) ($deleteOrChangeAcl -bor $genericAll)
    foreach ($folder in $directories[1..($directories.Count - 1)]) {
        if (!(Test-Path -LiteralPath $folder)) { New-ProtectedDirectory $folder }
        $item = Get-Item -LiteralPath $folder -Force
        if (!$item.PSIsContainer) { throw "安装路径中存在同名文件：$folder" }
        $risk = if ($folder -eq $path) { $modifyContents } else { $replaceDirectory }
        Assert-ProtectedPath $item $risk -IncludeInheritOnly:($folder -eq $path)
    }
    if ((Get-ChildItem -LiteralPath $path -Force | Select-Object -First 1) -and
        (!(Test-Path -LiteralPath (Join-Path $path $serviceExe) -PathType Leaf) -or
         !(Test-Path -LiteralPath (Join-Path $path $appExe) -PathType Leaf))) {
        throw '安装目录已包含其他文件。请选择空文件夹或现有的 StudyLock 安装目录。'
    }
    $pending = [Collections.Generic.Queue[string]]::new()
    $pending.Enqueue($path)
    while ($pending.Count -gt 0) {
        foreach ($child in Get-ChildItem -LiteralPath ($pending.Dequeue()) -Force) {
            Assert-ProtectedPath $child $modifyContents -IncludeInheritOnly
            if ($child.PSIsContainer) { $pending.Enqueue($child.FullName) }
        }
    }
}

Assert-Elevated

foreach ($name in @($serviceExe, $appExe, 'StudyLock.App.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $SourceDir $name) -PathType Leaf)) {
        throw "安装文件不完整，缺少 $name。"
    }
}

$InstallDir = $InstallDir.Trim().Replace('/', '\')
if ($InstallDir -notmatch '^[A-Za-z]:\\[^:]' -or $InstallDir.IndexOf(':', 2) -ge 0) {
    throw '请输入本机磁盘上的完整文件夹路径。'
}
$InstallDir = [IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
if ($InstallDir.Length -le 2) { throw '请选择磁盘下的独立文件夹。' }
$dataDir = Join-Path $env:ProgramData 'StudyLock'
if ($InstallDir -eq $dataDir -or $InstallDir.StartsWith("$dataDir\", [StringComparison]::OrdinalIgnoreCase) -or
    $dataDir.StartsWith("$InstallDir\", [StringComparison]::OrdinalIgnoreCase)) {
    throw '安装目录不能与学习数据目录重叠。'
}
foreach ($path in @($dataDir, (Join-Path $dataDir 'decks'),
        (Join-Path $dataDir 'published'), (Join-Path $dataDir 'logs'), (Join-Path $dataDir 'releases'))) {
    if ((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "安装路径指向了重定向目录：$path"
    }
}

if (Get-Process -Name 'StudyLock.App' -ErrorAction SilentlyContinue) {
    throw '请先结束当前学习并退出背词锁，再运行安装程序。'
}

Initialize-InstallDirectory $InstallDir

$existing = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
$binary = '"' + (Join-Path $InstallDir $serviceExe) + '"'
$installedApp = Join-Path $InstallDir $appExe
$existingConfig = if ($existing) { Get-CimInstance Win32_Service -Filter "Name='$serviceName'" }
if ($existing -and !$existingConfig) { throw '无法读取已安装守卫服务的路径。' }
$wasRunning = $existing -and $existing.Status -ne 'Stopped'
$newService = $false
$updatedService = $false
try {
    if ($wasRunning) {
        Write-Host '==> 暂停旧版守卫服务' -ForegroundColor Cyan
        Stop-Service -Name $serviceName
        $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(20))
        if (Get-Process -Name 'StudyLock.App' -ErrorAction SilentlyContinue) {
            throw '背词锁仍在运行。请结束当前学习并退出后重试。'
        }
    }

    Write-Host "==> 复制程序到 $InstallDir" -ForegroundColor Cyan
    foreach ($entry in Get-ChildItem -LiteralPath $SourceDir) {
        Copy-Item -LiteralPath $entry.FullName -Destination $InstallDir -Recurse -Force
    }

    Write-Host '==> 生成学习界面哈希清单（exe + dll，服务拉起前核对）' -ForegroundColor Cyan
    $manifestLines = foreach ($file in @($installedApp, (Join-Path $InstallDir 'StudyLock.App.dll'))) {
        $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $(Split-Path -Leaf $file)"
    }
    Set-Content -LiteralPath ($installedApp + '.sha256') -Value $manifestLines -Encoding ASCII

    Write-Host '==> 收紧数据目录权限（SYSTEM + Administrators）' -ForegroundColor Cyan
    foreach ($sub in @('', 'decks', 'published', 'logs', 'releases')) {
        $path = if ($sub) { Join-Path $dataDir $sub } else { $dataDir }
        New-Item -ItemType Directory -Path $path -Force | Out-Null
        # 关闭继承并只保留 SYSTEM / Administrators，标准用户无法读取状态库、密钥与词库。
        & icacls.exe $path /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "无法设置数据目录权限：$path" }
        & icacls.exe $path /inheritance:r | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "无法关闭数据目录权限继承：$path" }
    }

    Write-Host '==> 注册并启动服务' -ForegroundColor Cyan
    if ($existing) {
        $result = Invoke-CimMethod -InputObject $existingConfig -MethodName Change -Arguments @{
            PathName = $binary
            StartMode = 'Automatic'
        }
        if ($result.ReturnValue -ne 0) { throw "无法更新守卫服务，Windows 错误码 $($result.ReturnValue)。" }
        $updatedService = $true
    } else {
        $serviceParams = @{
            Name = $serviceName
            BinaryPathName = $binary
            StartupType = 'Automatic'
            DisplayName = 'StudyLock 学习锁定 守卫服务'
            Description = '保存学习状态并恢复未完成的锁定会话。'
        }
        New-Service @serviceParams | Out-Null
        $newService = $true
    }
    & sc.exe failure $serviceName reset= 86400 actions= restart/5000/restart/15000/restart/60000 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "无法设置守卫服务的重启策略，Windows 错误码 $LASTEXITCODE。" }
    Start-Service -Name $serviceName
    $svc = Get-Service -Name $serviceName
    $svc.WaitForStatus('Running', [TimeSpan]::FromSeconds(20))
    Write-Host "    服务状态：$($svc.Status)"
} catch {
    $installFailure = $_
    try {
        if ($newService -or $updatedService) {
            $svc = Get-Service -Name $serviceName
            if ($svc.Status -ne 'Stopped') {
                Stop-Service -Name $serviceName
                $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(20))
            }
        }
        if ($newService) {
            & sc.exe delete $serviceName | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "无法撤销新服务，Windows 错误码 $LASTEXITCODE。" }
        } elseif ($updatedService) {
            $mode = if ($existingConfig.StartMode -eq 'Auto') { 'Automatic' } else { $existingConfig.StartMode }
            $result = Invoke-CimMethod -InputObject $existingConfig -MethodName Change -Arguments @{
                PathName = $existingConfig.PathName
                StartMode = $mode
            }
            if ($result.ReturnValue -ne 0) { throw "无法恢复守卫服务的原配置，Windows 错误码 $($result.ReturnValue)。" }
        }
        if ($wasRunning) { Start-Service -Name $serviceName }
    } catch {
        Write-Warning "无法恢复原守卫服务状态。$($_.Exception.Message)"
    }
    throw $installFailure
}

Write-Host '==> 注册 studylock:// 链接协议（HKLM，整机生效）' -ForegroundColor Cyan
$protocolScript = Join-Path $PSScriptRoot 'register-protocol.ps1'
if (Test-Path -LiteralPath $protocolScript) {
    $registerCurrentUser = Test-Path -LiteralPath 'HKCU:\Software\Classes\studylock'
    try {
        & $protocolScript -AppPath $installedApp
    } catch {
        $registerCurrentUser = $true
    }
    if ($registerCurrentUser) {
        try {
            & $protocolScript -AppPath $installedApp -CurrentUser
        } catch {
            Write-Warning "链接协议登记失败，可以从开始菜单启动 StudyLock。$($_.Exception.Message)"
        }
    }
}

$programs = [Environment]::GetFolderPath([Environment+SpecialFolder]::CommonPrograms)
try {
    if ([string]::IsNullOrWhiteSpace($programs)) { throw '找不到系统开始菜单目录。' }
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut((Join-Path $programs 'StudyLock.lnk'))
    $shortcut.TargetPath = $installedApp
    $shortcut.WorkingDirectory = $InstallDir
    $shortcut.Save()
} catch {
    Write-Warning "无法创建开始菜单快捷方式。可以直接运行 $installedApp。$($_.Exception.Message)"
}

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
Write-Host '  开启强制模式后，从学习界面开始学习或加练时会锁定。'
