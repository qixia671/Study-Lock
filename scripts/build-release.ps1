#requires -Version 5.1
<#
.SYNOPSIS
    发布 StudyLock 到 dist\StudyLock（服务 + 学习界面 + 管理工具 + 签名工具）。

.DESCRIPTION
    默认发布为"依赖框架"模式，目标机器需要安装 .NET 10 桌面运行时；
    加 -SelfContained 会把运行时一起打进去（体积约 200MB，但拷走就能用）。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\build-release.ps1
    powershell -ExecutionPolicy Bypass -File scripts\build-release.ps1 -SelfContained
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [switch]$SelfContained
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root 'dist\StudyLock'
$stage = Join-Path $root '.publish\StudyLock'
$dotnet = $env:STUDYLOCK_DOTNET
if (-not $dotnet) {
    $local = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $local) { $dotnet = $local }
    elseif ($cmd) { $dotnet = $cmd.Source }
    else { throw '找不到 dotnet：请安装 .NET 10 SDK，或设置 STUDYLOCK_DOTNET 指向 dotnet.exe。' }
}

# 本机代理可能指向未运行的 127.0.0.1:7890，还原前先清掉，避免 NU1301。
$env:HTTP_PROXY = ''
$env:HTTPS_PROXY = ''
$env:ALL_PROXY = ''
$env:NO_PROXY = '*'

$selfContainedValue = if ($SelfContained) { 'true' } else { 'false' }

Write-Host "==> 清理发布暂存目录 $stage" -ForegroundColor Cyan
if (Test-Path -LiteralPath $stage) {
    Remove-Item -LiteralPath $stage -Recurse -Force
}
New-Item -ItemType Directory -Path $stage -Force | Out-Null

Write-Host "==> 发布守卫服务（$Configuration / $Runtime / 自包含=$SelfContained）" -ForegroundColor Cyan
& $dotnet publish (Join-Path $root 'src\StudyLock.Service\StudyLock.Service.csproj') `
    -c $Configuration -r $Runtime --self-contained $selfContainedValue -o $stage --nologo
if ($LASTEXITCODE -ne 0) { throw '发布服务失败。' }

Write-Host '==> 发布学习界面' -ForegroundColor Cyan
& $dotnet publish (Join-Path $root 'src\StudyLock.App\StudyLock.App.csproj') `
    -c $Configuration -r $Runtime --self-contained $selfContainedValue -o $stage --nologo
if ($LASTEXITCODE -ne 0) { throw '发布学习界面失败。' }

Write-Host '==> 发布管理工具与签名工具' -ForegroundColor Cyan
foreach ($project in @('src\StudyLock.Admin\StudyLock.Admin.csproj', 'src\StudyLock.Signer\StudyLock.Signer.csproj')) {
    & $dotnet publish (Join-Path $root $project) `
        -c $Configuration -r $Runtime --self-contained $selfContainedValue -o $stage --nologo
    if ($LASTEXITCODE -ne 0) { throw "发布 $project 失败。" }
}

# 用 robocopy 合并到 dist，而不是先删目录：如果用户正开着 dist 里的程序，
# 被映射的运行时 DLL（例如 clrjit.dll）删不掉；robocopy 会跳过没变化的文件，
# 只覆盖真正更新的 exe/dll，因此不需要停止正在运行的程序也能完成发布。
Write-Host "==> 合并到 $dist" -ForegroundColor Cyan
New-Item -ItemType Directory -Path $dist -Force | Out-Null
& robocopy $stage $dist /E /NFL /NDL /NJH /NJS /NP /R:2 /W:1 | Out-Null
if ($LASTEXITCODE -ge 8) { throw "复制到 $dist 失败（robocopy 退出码 $LASTEXITCODE）。" }

Write-Host '==> 生成界面哈希清单（exe + dll，服务拉起前核对）' -ForegroundColor Cyan
$appExe = Join-Path $dist 'StudyLock.App.exe'
$appDll = Join-Path $dist 'StudyLock.App.dll'
$manifestLines = @()
foreach ($file in @($appExe, $appDll)) {
    if (Test-Path -LiteralPath $file) {
        $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
        $manifestLines += "$hash  $(Split-Path -Leaf $file)"
        Write-Host "    $(Split-Path -Leaf $file) $hash"
    }
}
if ($manifestLines.Count -eq 0) { throw '找不到界面二进制，无法生成哈希清单。' }
Set-Content -LiteralPath ($appExe + '.sha256') -Value $manifestLines -Encoding ASCII

Write-Host '==> 附带监督人/发布者静态网页（web/）' -ForegroundColor Cyan
$webSource = Join-Path $root 'web'
if (Test-Path -LiteralPath $webSource) {
    $webTarget = Join-Path $dist 'web'
    if (Test-Path -LiteralPath $webTarget) { Remove-Item -LiteralPath $webTarget -Recurse -Force }
    Copy-Item -Path $webSource -Destination $webTarget -Recurse -Force
    Write-Host "    web/ -> $webTarget"

    # 网页是纯静态 JS：发布前做一次语法检查，避免出现"点了没反应"（脚本根本没解析成功）。
    $node = Get-Command node -ErrorAction SilentlyContinue
    if ($node) {
        foreach ($js in Get-ChildItem -LiteralPath $webTarget -Filter *.js -File) {
            & $node.Source --check $js.FullName 2>&1 | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "网页脚本语法错误：$($js.Name)" }
        }
        Write-Host '    web/*.js 语法检查通过'
    } else {
        Write-Warning '没找到 node，跳过 web/*.js 语法检查。'
    }
} else {
    Write-Warning '没有找到 web/ 目录，跳过静态网页。'
}
Write-Host '==> 附带示例词库与设置模板' -ForegroundColor Cyan
Copy-Item -Path (Join-Path $root 'samples') -Destination $dist -Recurse -Force
Copy-Item -Path (Join-Path $root 'README.md') -Destination $dist -Force -ErrorAction SilentlyContinue

Write-Host ''
Write-Host "发布完成：$dist" -ForegroundColor Green
Write-Host '  安装（管理员）：powershell -ExecutionPolicy Bypass -File scripts\install.ps1'
Write-Host '  直接试用：StudyLock.App.exe（没装服务时用本机守护，规则相同但保护力较弱）'
