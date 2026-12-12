param([Parameter(Mandatory=$true)][string]$Folder)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path "$PSScriptRoot/../..").Path
. "$repo/scripts/find-build-tools.ps1"
$vs=& (Find-PaneVsWhere) @('-latest','-products','*','-requires','Microsoft.VisualStudio.Component.VC.Tools.x86.x64','-property','installationPath')
Import-Module (Join-Path $vs 'Common7/Tools/Microsoft.VisualStudio.DevShell.dll')
Enter-VsDevShell -VsInstallPath $vs -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64' | Out-Null
$out=New-Item -ItemType Directory -Force "$repo/out/tests/181"
& cl.exe @('/nologo','/utf-8','/std:c++17','/EHsc',"$PSScriptRoot/RecordAudio181.cpp","/Fo$out/RecordAudio181.obj","/Fe$out/RecordAudio181.exe",'/link','windowsapp.lib','mfplat.lib','mfreadwrite.lib','mfuuid.lib','wer.lib')
if($LASTEXITCODE){exit $LASTEXITCODE}
& "$out/RecordAudio181.exe" $Folder
exit $LASTEXITCODE
