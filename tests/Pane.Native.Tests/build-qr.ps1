$ErrorActionPreference='Stop'
$repo=(Resolve-Path "$PSScriptRoot/../..").Path
. "$repo/scripts/find-build-tools.ps1"
$vs=& (Find-PaneVsWhere) @('-latest','-products','*','-requires','Microsoft.VisualStudio.Component.VC.Tools.x86.x64','-property','installationPath')
Import-Module (Join-Path $vs 'Common7/Tools/Microsoft.VisualStudio.DevShell.dll')
Enter-VsDevShell -VsInstallPath $vs -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64' | Out-Null
$out=New-Item -ItemType Directory -Force "$repo/out/tests/qr"
$quirc=Join-Path $repo 'src/Pane.Native/quirc'
& cl.exe @('/nologo','/utf-8','/std:c11','/MT','/O2','/c',"/Fo$out/","$quirc/identify.c","$quirc/decode.c","$quirc/version_db.c")
if($LASTEXITCODE){exit $LASTEXITCODE}
& cl.exe @('/nologo','/utf-8','/std:c++17','/EHsc','/MT','/W4','/WX',"$PSScriptRoot/QrGridTests.cpp","/Fo$out/","/Fe$out/QrGridTests.exe","$out/identify.obj","$out/decode.obj","$out/version_db.obj")
if($LASTEXITCODE){exit $LASTEXITCODE}
& "$out/QrGridTests.exe"
exit $LASTEXITCODE
