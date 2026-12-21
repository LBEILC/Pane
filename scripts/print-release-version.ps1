param([Parameter(Mandatory)][string]$NotesDirectory, [string]$VersionOverride)
# 专供 MSBuild 直接调用输出发版版本号；不要被其他脚本点源，避免覆盖调用方同名参数。
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'release-version.ps1')
Get-PaneReleaseVersion $NotesDirectory $VersionOverride
