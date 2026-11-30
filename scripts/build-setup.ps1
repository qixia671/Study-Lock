#requires -Version 5.1
[CmdletBinding()]
param(
    [string]$OutputDir = (Join-Path (Split-Path -Parent $PSScriptRoot) 'dist')
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dotnet = $env:STUDYLOCK_DOTNET
if (-not $dotnet) {
    $localSdk = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
    $dotnet = if (Test-Path -LiteralPath $localSdk) { $localSdk } else { (Get-Command dotnet -ErrorAction Stop).Source }
}

$framework = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
if (!(Test-Path -LiteralPath $compiler)) {
    throw '需要 Windows .NET Framework 4.8 的 C# 编译器。'
}

$tempRoot = [IO.Path]::GetTempPath().TrimEnd('\')
$work = Join-Path $tempRoot ('StudyLock-Setup-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $payload = Join-Path $work 'payload'
    foreach ($name in @('Service', 'App', 'Admin', 'Signer')) {
        $project = Join-Path $root "src\StudyLock.$name\StudyLock.$name.csproj"
        & $dotnet publish $project --artifacts-path (Join-Path $work 'artifacts') -c Release -r win-x64 `
            --self-contained true -p:DebugType=None -p:DebugSymbols=false -o $payload --nologo
        if ($LASTEXITCODE -ne 0) { throw "发布 StudyLock.$name 失败。" }
    }

    $bundledScripts = Join-Path $payload 'scripts'
    New-Item -ItemType Directory -Path $bundledScripts | Out-Null
    foreach ($name in @('install.ps1', 'uninstall.ps1', 'register-protocol.ps1')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $bundledScripts
    }
    foreach ($name in @('web', 'samples', 'README.md')) {
        Copy-Item -LiteralPath (Join-Path $root $name) -Destination $payload -Recurse
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = Join-Path $work 'payload.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($payload, $archive, [IO.Compression.CompressionLevel]::Optimal, $false)
    $compiled = Join-Path $work 'Setup.exe'
    $options = @(
        '/nologo', '/optimize+', '/codepage:65001', '/target:winexe', '/platform:x64',
        "/out:$compiled", "/resource:$archive,StudyLock.Payload.zip",
        ('/win32manifest:' + (Join-Path $PSScriptRoot 'Setup.manifest')),
        ('/win32icon:' + (Join-Path $root 'src\StudyLock.App\assets\app.ico'))
    )
    foreach ($name in 'System.Drawing', 'System.Windows.Forms', 'System.IO.Compression', 'System.IO.Compression.FileSystem') {
        $options += '/reference:' + (Join-Path $framework "$name.dll")
    }
    & $compiler @options (Join-Path $PSScriptRoot 'Setup.cs')
    if ($LASTEXITCODE -ne 0) { throw '编译 Setup.exe 失败。' }

    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
    $result = Join-Path (Get-Item -LiteralPath $OutputDir).FullName 'Setup.exe'
    Copy-Item -LiteralPath $compiled -Destination $result -Force
    Get-Item -LiteralPath $result
}
finally {
    $folder = Get-Item -LiteralPath $work
    if ($folder.FullName -eq $work -and $folder.Parent.FullName -eq $tempRoot -and
        -not ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $work -Recurse -Force
    }
}
