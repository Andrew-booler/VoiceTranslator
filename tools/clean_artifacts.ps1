<#
.SYNOPSIS
    清理 VoiceTranslator 的构建/验收副产物目录，保留本地 SDK 与发布产物。

.DESCRIPTION
    默认只清理 artifacts\eval 与 artifacts\diag 中**修改时间超过 N 天**（默认 7 天）的文件，
    删除后清掉空目录。artifacts\dotnet（本地 .NET 10 SDK）与 artifacts\dist（发布包）永不清理。

    默认是 dry-run：只打印将删除的项，不动任何文件；确认后加 -Apply 才真正删除。
    发版（打 tag / 出 zip）后执行一次，见 docs\开发规范.md §8.3。

.PARAMETER Days
    保留天数，默认 7。

.PARAMETER Targets
    要清理的目录（相对仓库根），默认 artifacts\eval、artifacts\diag。

.PARAMETER Apply
    真正执行删除；不加时只做 dry-run。

.PARAMETER Yes
    跳过交互确认（供脚本/CI 使用，必须同时加 -Apply）。

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\clean_artifacts.ps1
    # dry-run：列出 7 天前的文件与总量

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\clean_artifacts.ps1 -Apply
    # 列出后询问 y/N，确认后删除
#>
[CmdletBinding()]
param(
    [int]$Days = 7,
    [string[]]$Targets = @('artifacts\eval', 'artifacts\diag'),
    [switch]$Apply,
    [switch]$Yes
)

$ErrorActionPreference = 'Stop'

# 受保护目录：即使被误写进 -Targets 也不会删除
$protectedRelative = @('artifacts\dotnet', 'artifacts\dist')

$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not (Test-Path (Join-Path $repoRoot 'VoiceTranslator.slnx'))) {
    throw "没有在仓库根找到 VoiceTranslator.slnx：$repoRoot（请把脚本放在 tools\ 下）"
}

function Resolve-FullPath([string]$relative) {
    return [System.IO.Path]::GetFullPath((Join-Path $repoRoot $relative))
}

function Test-Protected([string]$fullPath) {
    foreach ($item in $protectedRelative) {
        $protectedFull = Resolve-FullPath $item
        if ($fullPath -eq $protectedFull -or $fullPath.StartsWith($protectedFull + [System.IO.Path]::DirectorySeparatorChar)) {
            return $true
        }
    }
    return $false
}

if ($Days -lt 0) { throw "-Days 不能为负：$Days" }

$cutoff = (Get-Date).AddDays(-$Days)
"仓库根：$repoRoot"
"保留天数：$Days（删除修改时间早于 $($cutoff.ToString('yyyy-MM-dd HH:mm')) 的文件）"
"受保护目录：$($protectedRelative -join '、')（永不清理）"
"模式：$(if ($Apply) { '执行删除（-Apply）' } else { 'dry-run（只打印，不删除）' })"
''

$plannedFiles = New-Object System.Collections.ArrayList
$plannedBytes = [long]0
$skippedTargets = New-Object System.Collections.ArrayList

foreach ($relative in $Targets) {
    $full = Resolve-FullPath $relative

    if (Test-Protected $full) {
        $skippedTargets.Add("$relative（受保护）") | Out-Null
        continue
    }

    if (-not (Test-Path $full)) {
        "跳过：$relative 不存在"
        continue
    }

    "扫描：$relative"
    $files = Get-ChildItem -LiteralPath $full -Recurse -File -Force -ErrorAction SilentlyContinue |
        Where-Object { $_.LastWriteTime -lt $cutoff } |
        Sort-Object LastWriteTime

    if (-not $files) {
        "  没有超过 $Days 天的文件"
        continue
    }

    foreach ($file in $files) {
        $plannedFiles.Add($file) | Out-Null
        $plannedBytes += $file.Length
        $ageDays = [math]::Round(((Get-Date) - $file.LastWriteTime).TotalDays, 1)
        $relativeFile = $file.FullName.Substring($repoRoot.Length).TrimStart('\')
        "  [{0,7:N1} 天] {1,10:N1} KB  {2}" -f $ageDays, ($file.Length / 1KB), $relativeFile
    }
    ''
}

if ($skippedTargets.Count -gt 0) {
    "已跳过受保护目标：$($skippedTargets -join '、')"
}

if ($plannedFiles.Count -eq 0) {
    '没有需要清理的文件，结束。'
    exit 0
}

"合计：$($plannedFiles.Count) 个文件，$([math]::Round($plannedBytes / 1MB, 2)) MB"

if (-not $Apply) {
    ''
    '以上为 dry-run 结果，未删除任何文件。确认无误后加 -Apply 执行。'
    exit 0
}

if (-not $Yes) {
    $answer = Read-Host "确认删除以上 $($plannedFiles.Count) 个文件？输入 y 继续"
    if ($answer -ne 'y') {
        '已取消，未删除任何文件。'
        exit 1
    }
}

$deleted = 0
$failed = 0
foreach ($file in $plannedFiles) {
    try {
        Remove-Item -LiteralPath $file.FullName -Force
        $deleted++
    } catch {
        $failed++
        "删除失败：$($file.FullName) — $($_.Exception.Message)"
    }
}

# 清掉清理后变空的子目录（不删目标目录本身）
$removedDirs = 0
foreach ($relative in $Targets) {
    $full = Resolve-FullPath $relative
    if (-not (Test-Path $full) -or (Test-Protected $full)) { continue }

    $dirs = Get-ChildItem -LiteralPath $full -Recurse -Directory -Force -ErrorAction SilentlyContinue |
        Sort-Object { $_.FullName.Length } -Descending
    foreach ($dir in $dirs) {
        if ((Get-ChildItem -LiteralPath $dir.FullName -Force -ErrorAction SilentlyContinue | Measure-Object).Count -eq 0) {
            Remove-Item -LiteralPath $dir.FullName -Force -ErrorAction SilentlyContinue
            $removedDirs++
        }
    }
}

"已删除 $deleted 个文件（失败 $failed），清理空目录 $removedDirs 个。"
if ($failed -gt 0) { exit 1 }
exit 0
