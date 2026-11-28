#requires -Version 5.1
<#
.SYNOPSIS
    对正在运行的 StudyLock Guard 服务做一次只读/训练模式的冒烟测试。

.DESCRIPTION
    连接用户态命名管道（默认 StudyLock.Guard.v1），依次执行：
      ping -> bootstrap -> decks -> session.start(训练模式) -> session.view
      -> session.answer -> session.heartbeat -> stats

    全程只创建"训练模式"会话（trainingMode=true），不会触发全屏锁定，
    也不会武装硬锁模式，因此可以安全地在开发机上反复运行。

.PARAMETER PipeName
    管道名，默认 StudyLock.Guard.v1。

.PARAMETER Cards
    要作答的卡片数量，默认 3。

.EXAMPLE
    pwsh -File scripts\smoke-test.ps1

.EXAMPLE
    # 服务用 --console 启动、指定了数据目录时，先启动服务再跑本脚本
    .\src\StudyLock.Service\bin\Debug\net10.0-windows\StudyLock.Service.exe --console --data C:\temp\sl-smoke
    pwsh -File scripts\smoke-test.ps1
#>
param(
    [string]$PipeName = 'StudyLock.Guard.v1',
    [int]$Cards = 3,
    [int]$ConnectTimeoutMs = 5000,
    [int]$ResponseTimeoutMs = 15000
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Core

$script:failures = 0

function Write-Step([string]$message) {
    Write-Host "==> $message" -ForegroundColor Cyan
}

function Write-Ok([string]$message) {
    Write-Host "    OK  $message" -ForegroundColor Green
}

function Write-Fail([string]$message) {
    $script:failures++
    Write-Host "    FAIL $message" -ForegroundColor Red
}

function New-Rpc([string]$action, $payload) {
    $request = [ordered]@{
        version = 1
        action  = $action
    }
    if ($null -ne $payload) {
        $request.data = $payload
    }

    return ($request | ConvertTo-Json -Depth 12 -Compress)
}

function Read-LineWithTimeout($reader, [int]$timeoutMs) {
    $task = $reader.ReadLineAsync()
    if (-not $task.Wait($timeoutMs)) {
        throw "等待服务响应超过 $timeoutMs 毫秒。"
    }

    return $task.Result
}

function Invoke-Rpc([string]$action, $payload = $null) {
    $pipe = New-Object System.IO.Pipes.NamedPipeClientStream('.', $PipeName, [System.IO.Pipes.PipeDirection]::InOut)
    try {
        $pipe.Connect($ConnectTimeoutMs)
        $pipe.ReadMode = [System.IO.Pipes.PipeTransmissionMode]::Byte
        $utf8 = New-Object System.Text.UTF8Encoding($false)
        $writer = New-Object System.IO.StreamWriter($pipe, $utf8, 4096, $true)
        $reader = New-Object System.IO.StreamReader($pipe, $utf8, $false, 4096, $true)
        $writer.AutoFlush = $true

        $writer.WriteLine((New-Rpc $action $payload))
        $line = Read-LineWithTimeout $reader $ResponseTimeoutMs
        if ([string]::IsNullOrWhiteSpace($line)) {
            throw '服务返回了空响应。'
        }

        return $line | ConvertFrom-Json
    }
    finally {
        $pipe.Dispose()
    }
}

function Assert-Ok($response, [string]$what) {
    if ($null -eq $response) {
        Write-Fail "$what：没有响应"
        return $false
    }

    if (-not $response.ok) {
        Write-Fail "$what：$($response.code) $($response.error)"
        return $false
    }

    Write-Ok $what
    return $true
}

Write-Step "连接管道 $PipeName"
try {
    $pong = Invoke-Rpc 'ping' $null
}
catch {
    Write-Fail "连不上 Guard 服务：$($_.Exception.Message)"
    Write-Host '    服务没运行？先执行：StudyLock.Service.exe --console --data <临时目录>' -ForegroundColor Yellow
    exit 1
}

if (-not (Assert-Ok $pong 'ping')) { exit 1 }
Write-Host "    服务时间：$($pong.data.utc)（协议 v$($pong.data.version)）"

Write-Step '读取 bootstrap'
$bootstrap = Invoke-Rpc 'bootstrap' $null
if (-not (Assert-Ok $bootstrap 'bootstrap')) { exit 1 }
Write-Host "    已锁定：$($bootstrap.data.locked)　原因：$($bootstrap.data.lockReason)"
Write-Host "    词库数量：$($bootstrap.data.decks.Count)　活动会话：$($bootstrap.data.hasActiveSession)"

Write-Step '读取词库列表'
$decks = Invoke-Rpc 'decks' $null
if (-not (Assert-Ok $decks 'decks')) { exit 1 }
foreach ($deck in $decks.data) {
    Write-Host ("    {0}　{1} 张卡（已掌握 {2}，到期 {3}）" -f $deck.name, $deck.cardCount, $deck.masteredCount, $deck.dueCount)
}

$deckId = $null
if ($decks.data.Count -gt 0) {
    $deckId = $decks.data[0].id
}

Write-Step '启动训练模式会话（不会锁定屏幕）'
$startPayload = @{
    goal                = 'masteryWords'
    targetWords         = 4
    minAccuracy         = 0.8
    targetMinutes       = 10
    maxDurationMinutes  = 30
    deckId              = $deckId
    trainingMode        = $true
}
$started = Invoke-Rpc 'session.start' $startPayload
if (-not (Assert-Ok $started 'session.start')) { exit 1 }
$sessionId = $started.data.session.id
Write-Host "    会话：$sessionId　契约：$($started.data.session.contractSummary)"
Write-Host "    首张卡：$($started.data.card.word)"

$view = $started
for ($i = 0; $i -lt $Cards; $i++) {
    if ($null -eq $view.data.card) {
        Write-Host '    已经没有可下发的卡片，提前结束。' -ForegroundColor Yellow
        break
    }

    $card = $view.data.card
    Write-Step "作答 $($i + 1)：$($card.word)"
    $answerPayload = @{
        sessionId         = $sessionId
        cardId            = $card.id
        quality           = 5
        reactionMs        = 1500
        clientMonotonicMs = 0
    }

    $answered = Invoke-Rpc 'session.answer' $answerPayload
    if (-not (Assert-Ok $answered "session.answer $($card.word)")) { exit 1 }
    $pct = [math]::Round(($answered.data.progress.percent * 100), 1)
Write-Host "    正确：$($answered.data.correct)　进度：$pct%　完成：$($answered.data.sessionCompleted)"
    if ($answered.data.sessionCompleted) {
        Write-Host '    契约已达成（训练模式），后续不再答题。' -ForegroundColor Green
        break
    }

    $view = Invoke-Rpc 'session.view' $null
    if (-not (Assert-Ok $view 'session.view')) { exit 1 }
}

Write-Step '发送心跳'
$heartbeatPayload = @{
    sessionId         = $sessionId
    clientMonotonicMs = 12345
    idleSeconds       = 0
    clientState       = 'smoke-test'
}
$heartbeat = Invoke-Rpc 'session.heartbeat' $heartbeatPayload
if (-not (Assert-Ok $heartbeat 'session.heartbeat')) { exit 1 }
Write-Host "    仍活跃：$($heartbeat.data.active)　剩余：$($heartbeat.data.remainingMs) 毫秒"

Write-Step '读取统计'
$stats = Invoke-Rpc 'stats' $null
if (-not (Assert-Ok $stats 'stats')) { exit 1 }
Write-Host "    会话 $($stats.data.totalSessions) 次（完成 $($stats.data.completedSessions)）　违约 $($stats.data.violations) 次"
Write-Host "    累计学习 $($stats.data.totalStudiedSeconds) 秒　已掌握单词 $($stats.data.masteredWords)/$($stats.data.totalWords)"

Write-Host ''
if ($script:failures -eq 0) {
    Write-Host '冒烟测试通过，没有发现管道/DTO/引擎层面的问题。' -ForegroundColor Green
    exit 0
}

Write-Host "冒烟测试失败：$($script:failures) 项。" -ForegroundColor Red
exit 1