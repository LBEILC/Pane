param([Parameter(Mandatory)][string]$Inputs, [Parameter(Mandatory)][string]$OutputDirectory, [switch]$Freeze, [switch]$Fetch)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '../../scripts/find-build-tools.ps1')
$vs=& (Find-PaneVsWhere) @('-latest','-products','*','-requires','Microsoft.VisualStudio.Component.VC.Tools.x86.x64','-property','installationPath')
if(!$vs){throw '缺少 x64 C++ 构建工具'}
Import-Module (Join-Path $vs 'Common7/Tools/Microsoft.VisualStudio.DevShell.dll')
Enter-VsDevShell -VsInstallPath $vs -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64' | Out-Null
$arguments=@((Join-Path $PSScriptRoot 'package.py'),$Inputs,$OutputDirectory)
if($Freeze){$arguments+='--freeze'}
if($Fetch){$arguments+='--fetch'}
& python @arguments
if($LASTEXITCODE){throw 'OCR 制包失败'}
