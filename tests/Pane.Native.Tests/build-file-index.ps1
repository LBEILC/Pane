# 编译文件名索引的测试程序；-Sanitize 打开地址检查；-CountHeap 统计没有释放的分配。
param([string]$Output=(Join-Path $PSScriptRoot 'bin'),[switch]$Sanitize,[switch]$CountHeap)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '../../scripts/find-build-tools.ps1')
$vs=& (Find-PaneVsWhere) @('-latest','-products','*','-requires','Microsoft.VisualStudio.Component.VC.Tools.x86.x64','-property','installationPath')
Import-Module (Join-Path $vs 'Common7/Tools/Microsoft.VisualStudio.DevShell.dll')
Enter-VsDevShell -VsInstallPath $vs -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64' | Out-Null
New-Item -ItemType Directory -Force $Output | Out-Null
$name=if($Sanitize){'FileIndexTests-asan'}elseif($CountHeap){'FileIndexTests-heap'}else{'FileIndexTests'}
[string[]]$extra=if($Sanitize){@('/fsanitize=address','/Zi','/O1',"/Fd$Output/$name.pdb")}elseif($CountHeap){@('/O2','/DCOUNT_HEAP')}else{@('/O2')}
& cl.exe @('/nologo','/utf-8','/std:c++17','/EHsc','/MT','/W4','/WX') @extra @((Join-Path $PSScriptRoot 'FileIndexTests.cpp'),"/Fo$Output/$name.obj","/Fe$Output/$name.exe")
if($LASTEXITCODE -ne 0){throw '文件名索引测试编译失败'}
