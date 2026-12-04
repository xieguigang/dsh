#Requires -Version 5.1
<#
.SYNOPSIS
    列出工作区里的文件，按扩展名汇总，并给出最大的若干个文件。

.DESCRIPTION
    这个脚本是 Harness Agent 工作台演示技能 workspace-inventory 的执行端。
    工作台会把子进程的工作目录设为工作区根目录，并注入 HARNESS_WORKSPACE。

.PARAMETER Path
    要统计的目录，默认取 $env:HARNESS_WORKSPACE，其次取当前工作目录。

.PARAMETER Top
    在报告中列出多少个最大的文件，默认 10。
#>
[CmdletBinding()]
param(
    [string]$Path,
    [int]$Top = 10
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

if ([string]::IsNullOrWhiteSpace($Path)) {
    if (-not [string]::IsNullOrWhiteSpace($env:HARNESS_WORKSPACE)) {
        $Path = $env:HARNESS_WORKSPACE
    }
    else {
        $Path = (Get-Location).Path
    }
}

if (-not (Test-Path -LiteralPath $Path -PathType Container)) {
    [Console]::Error.WriteLine("the folder does not exist: $Path")
    exit 2
}

$root = (Resolve-Path -LiteralPath $Path).Path.TrimEnd('\', '/')

# .harness 是工作台自己的产物目录，不属于用户数据，统计时跳过
$files = Get-ChildItem -LiteralPath $root -Recurse -File -Force -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -notlike (Join-Path $root '.harness') -and $_.FullName -notlike ((Join-Path $root '.harness') + '\*') }

$totalFiles = @($files).Count
$totalBytes = 0L

foreach ($file in $files) {
    $totalBytes += $file.Length
}

Write-Output ("Workspace: {0}" -f $root)
Write-Output ("Files: {0}   Size: {1:N1} KB" -f $totalFiles, ($totalBytes / 1KB))
Write-Output ''

$byExtension = @(
    $files |
        Group-Object { if ([string]::IsNullOrEmpty($_.Extension)) { '(none)' } else { $_.Extension.ToLowerInvariant() } } |
        ForEach-Object {
            [pscustomobject]@{
                ext   = $_.Name
                count = $_.Count
                bytes = [long](($_.Group | Measure-Object -Property Length -Sum).Sum)
            }
        } |
        Sort-Object -Property bytes -Descending
)

foreach ($item in $byExtension) {
    Write-Output ("{0,-10} {1,5}  {2,10:N1} KB" -f $item.ext, $item.count, ($item.bytes / 1KB))
}

Write-Output ''

$largest = @(
    $files |
        Sort-Object -Property Length -Descending |
        Select-Object -First ([Math]::Max(1, $Top)) |
        ForEach-Object {
            [pscustomobject]@{
                path  = $_.FullName.Substring($root.Length).TrimStart('\', '/')
                bytes = [long]$_.Length
            }
        }
)

Write-Output '```json'
$payload = [pscustomobject]@{
    workspace  = $root
    totalFiles = $totalFiles
    totalBytes = [long]$totalBytes
    byExtension = $byExtension
    largest     = $largest
}

Write-Output ($payload | ConvertTo-Json -Depth 5 -Compress)
Write-Output '```'

exit 0
