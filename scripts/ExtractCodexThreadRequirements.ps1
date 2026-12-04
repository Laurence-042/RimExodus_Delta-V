[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [string]$Thread,

    [string]$CodexHome,

    [string]$OutputPath
)

$ErrorActionPreference = 'Stop'

function Get-ThreadId([string]$Value) {
    $trimmed = $Value.Trim()
    if ($trimmed -match '^codex://threads/(?<id>[0-9a-fA-F-]+)(?:[/?#].*)?$') {
        $trimmed = $Matches.id
    }
    if ($trimmed -notmatch '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$') {
        throw "Thread must be a Codex thread URL or UUID, got '$Value'."
    }
    return $trimmed.ToLowerInvariant()
}

function Get-MessageText($Payload) {
    $parts = @($Payload.content | Where-Object { $_.type -eq 'input_text' } |
        ForEach-Object { [string]$_.text })
    return (($parts -join "`n") -replace "`r`n?", "`n").Trim()
}

function Get-MessageCategory([string]$Text) {
    if ($Text -match '(?s)^\s*(?:# AGENTS\.md instructions for|<environment_context>|<app-context>|<codex_apps_client_time_context>)') {
        return 'Context'
    }
    if ($Text -match '^\s*(?:做吧|继续|可以|好|好的|确认|同意|执行|开始吧|没问题)[。！!？?\s]*$') {
        return 'Approval'
    }
    if ($Text -match '(?:不对|不是|搞错|撤回|改成|改为|需要明确|架构要求|唯一的|唯一一套|必须|不得|不能有|正确方向|定案)') {
        return 'Correction'
    }
    return 'Requirement'
}

function Add-QuotedText([System.Text.StringBuilder]$Builder, [string]$Text) {
    foreach ($line in ($Text -split "`n", -1)) {
        [void]$Builder.AppendLine(('> ' + $line))
    }
    [void]$Builder.AppendLine()
}

$threadId = Get-ThreadId $Thread
if ([string]::IsNullOrWhiteSpace($CodexHome)) {
    if (-not [string]::IsNullOrWhiteSpace($env:CODEX_HOME)) {
        $CodexHome = $env:CODEX_HOME
    }
    elseif (-not [string]::IsNullOrWhiteSpace($env:USERPROFILE)) {
        $CodexHome = Join-Path $env:USERPROFILE '.codex'
    }
    else {
        throw 'Pass -CodexHome because neither CODEX_HOME nor USERPROFILE is available.'
    }
}

$codexRoot = [IO.Path]::GetFullPath($CodexHome)
$sessionRoot = Join-Path $codexRoot 'sessions'
if (-not (Test-Path -LiteralPath $sessionRoot -PathType Container)) {
    throw "Codex session directory does not exist: $sessionRoot"
}

$sourceFiles = @(Get-ChildItem -LiteralPath $sessionRoot -Recurse -File -Filter "*$threadId*.jsonl" |
    Sort-Object FullName)
if ($sourceFiles.Count -eq 0) {
    throw "No local Codex rollout files were found for thread $threadId under $sessionRoot."
}

$byId = @{}
foreach ($sourceFile in $sourceFiles) {
    $lineNumber = 0
    $stream = [IO.FileStream]::new($sourceFile.FullName, [IO.FileMode]::Open,
        [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
    $reader = [IO.StreamReader]::new($stream, [Text.Encoding]::UTF8, $true)
    try {
        while (($line = $reader.ReadLine()) -ne $null) {
            $lineNumber++
            if ([string]::IsNullOrWhiteSpace($line)) { continue }
            try {
                $record = $line | ConvertFrom-Json -Depth 100
            }
            catch {
                throw "Invalid JSON in $($sourceFile.FullName):$lineNumber. $($_.Exception.Message)"
            }
            if ($record.type -ne 'response_item' -or $record.payload.type -ne 'message' -or
                $record.payload.role -ne 'user') {
                continue
            }
            $messageId = [string]$record.payload.id
            $text = Get-MessageText $record.payload
            if ([string]::IsNullOrWhiteSpace($messageId) -or [string]::IsNullOrWhiteSpace($text)) { continue }
            $timestamp = [DateTimeOffset]::Parse([string]$record.timestamp,
                [Globalization.CultureInfo]::InvariantCulture,
                [Globalization.DateTimeStyles]::RoundtripKind)
            $relativeSource = [IO.Path]::GetRelativePath($sessionRoot, $sourceFile.FullName)
            $candidate = [pscustomobject]@{
                Id = $messageId
                Timestamp = $timestamp
                Text = $text
                Category = Get-MessageCategory $text
                Source = $relativeSource
                SourceLine = $lineNumber
            }
            if ($byId.ContainsKey($messageId)) {
                $existing = $byId[$messageId]
                if ($existing.Text -cne $candidate.Text -or $existing.Timestamp -ne $candidate.Timestamp) {
                    throw "Message id $messageId has conflicting local records."
                }
                continue
            }
            $byId.Add($messageId, $candidate)
        }
    }
    finally {
        $reader.Dispose()
        $stream.Dispose()
    }
}

$messages = @($byId.Values | Sort-Object Timestamp, Id)
if ($messages.Count -eq 0) {
    throw "The rollout files for thread $threadId contain no user messages."
}

if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
    $OutputPath = Join-Path $repoRoot "Source/obj/ThreadRequirements/$threadId.md"
}
$resolvedOutput = [IO.Path]::GetFullPath($OutputPath)
$outputDirectory = Split-Path -Parent $resolvedOutput
[IO.Directory]::CreateDirectory($outputDirectory) | Out-Null

$corrections = @($messages | Where-Object Category -eq 'Correction' |
    Sort-Object @{ Expression = 'Timestamp'; Descending = $true }, Id)
$requirements = @($messages | Where-Object Category -in @('Requirement', 'Correction'))
$approvals = @($messages | Where-Object Category -eq 'Approval')
$contexts = @($messages | Where-Object Category -eq 'Context')

$builder = [System.Text.StringBuilder]::new()
[void]$builder.AppendLine('# Codex 聊天用户需求来源')
[void]$builder.AppendLine()
[void]$builder.AppendLine("- Thread: ``$threadId``")
[void]$builder.AppendLine("- 本地 rollout 文件：$($sourceFiles.Count)")
[void]$builder.AppendLine("- 唯一用户消息：$($messages.Count)")
[void]$builder.AppendLine("- 需求／修正候选：$($requirements.Count)")
[void]$builder.AppendLine("- 简短批准：$($approvals.Count)")
[void]$builder.AppendLine("- 注入上下文：$($contexts.Count)")
[void]$builder.AppendLine()
[void]$builder.AppendLine('本文件只整理用户原文并提供可追溯索引，不自行裁决冲突。较晚的修正消息优先展示；更新正式实施计划时仍须逐条判断其是否覆盖较早要求。')
[void]$builder.AppendLine()

[void]$builder.AppendLine('## 优先核对：修正、否定与架构定案')
[void]$builder.AppendLine()
if ($corrections.Count -eq 0) {
    [void]$builder.AppendLine('未由关键词规则识别出修正消息。')
    [void]$builder.AppendLine()
}
foreach ($message in $corrections) {
    [void]$builder.AppendLine("### $($message.Timestamp.ToUniversalTime().ToString('yyyy-MM-dd HH:mm:ss'))Z · ``$($message.Id)``")
    [void]$builder.AppendLine()
    [void]$builder.AppendLine("来源：``$($message.Source):$($message.SourceLine)``")
    [void]$builder.AppendLine()
    Add-QuotedText $builder $message.Text
}

[void]$builder.AppendLine('## 按时间排列的需求与修正原文')
[void]$builder.AppendLine()
$ordinal = 0
foreach ($message in $requirements) {
    $ordinal++
    $label = if ($message.Category -eq 'Correction') { '修正／架构' } else { '需求' }
    [void]$builder.AppendLine("### $ordinal. $label · $($message.Timestamp.ToUniversalTime().ToString('yyyy-MM-dd HH:mm:ss'))Z")
    [void]$builder.AppendLine()
    [void]$builder.AppendLine("消息：``$($message.Id)``；来源：``$($message.Source):$($message.SourceLine)``")
    [void]$builder.AppendLine()
    Add-QuotedText $builder $message.Text
}

[void]$builder.AppendLine('## 简短批准与继续指令')
[void]$builder.AppendLine()
foreach ($message in $approvals) {
    [void]$builder.AppendLine("- $($message.Timestamp.ToUniversalTime().ToString('yyyy-MM-dd HH:mm:ss'))Z · ``$($message.Id)`` · $($message.Text)")
}
if ($approvals.Count -eq 0) { [void]$builder.AppendLine('- 无') }
[void]$builder.AppendLine()

[void]$builder.AppendLine('## 上下文类用户消息')
[void]$builder.AppendLine()
[void]$builder.AppendLine('这些消息保留用于审计，但不自动视为本功能需求。')
[void]$builder.AppendLine()
foreach ($message in $contexts) {
    [void]$builder.AppendLine("### $($message.Timestamp.ToUniversalTime().ToString('yyyy-MM-dd HH:mm:ss'))Z · ``$($message.Id)``")
    [void]$builder.AppendLine()
    [void]$builder.AppendLine("来源：``$($message.Source):$($message.SourceLine)``")
    [void]$builder.AppendLine()
    Add-QuotedText $builder $message.Text
}
if ($contexts.Count -eq 0) { [void]$builder.AppendLine('无。') }
[void]$builder.AppendLine()

[void]$builder.AppendLine('## 来源文件')
[void]$builder.AppendLine()
foreach ($sourceFile in $sourceFiles) {
    [void]$builder.AppendLine("- ``$([IO.Path]::GetRelativePath($sessionRoot, $sourceFile.FullName))``")
}

$encoding = [Text.UTF8Encoding]::new($false)
[IO.File]::WriteAllText($resolvedOutput, $builder.ToString(), $encoding)
$hash = (Get-FileHash -LiteralPath $resolvedOutput -Algorithm SHA256).Hash.ToLowerInvariant()

[pscustomobject]@{
    ThreadId = $threadId
    SourceFiles = $sourceFiles.Count
    UserMessages = $messages.Count
    RequirementCandidates = $requirements.Count
    Corrections = $corrections.Count
    Approvals = $approvals.Count
    ContextMessages = $contexts.Count
    OutputPath = $resolvedOutput
    SHA256 = $hash
}
