param([switch]$DialogSearch,[switch]$Metadata,[switch]$SuperPanel,[switch]$NoGlobalHotkeys)
$ErrorActionPreference='Stop'
$repo=Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path $repo 'scripts/find-build-tools.ps1')
$vs=& (Find-PaneVsWhere) @('-latest','-products','*','-requires','Microsoft.VisualStudio.Component.VC.Tools.x86.x64','-property','installationPath')
Import-Module (Join-Path $vs 'Common7/Tools/Microsoft.VisualStudio.DevShell.dll')
Enter-VsDevShell -VsInstallPath $vs -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64' | Out-Null
$out=Join-Path $repo '.codex-runs/038'
New-Item -ItemType Directory -Force $out | Out-Null
& cl.exe @('/nologo','/utf-8','/std:c++17','/EHsc','/MT','/W4','/WX',"$PSScriptRoot/FolderJumpTests.cpp","/Fo$out/FolderJumpTests.obj","/Fe$out/FolderJumpTests.exe",'/link','user32.lib','advapi32.lib','shell32.lib','shlwapi.lib','ole32.lib','oleaut32.lib','uuid.lib','comdlg32.lib')
if($LASTEXITCODE -ne 0){throw 'Folder jump tests build failed'}
. (Join-Path $repo 'scripts/remove-tree.ps1')
Add-Type -Path (Join-Path $repo 'experiments/027-idle/HiddenDesktop.cs')
$log=Join-Path $out $(if($DialogSearch){'dialog-search.log'}else{'hidden.log'})
$arguments=@($log)
if($SuperPanel){$arguments+='--148'}
if($Metadata){$arguments+='--125'}
if($DialogSearch){$arguments+='--107'}
if($NoGlobalHotkeys){$arguments+='--no-global-hotkeys'}
# 完整套件会连续打开 80 轮真实对话框，总预算与是否注册热键无关。
$fullSuite=!($DialogSearch -or $Metadata -or $SuperPanel)
$timeout=if($fullSuite -or $NoGlobalHotkeys){600000}else{240000}
$code=Invoke-PaneTemporaryScope 'Pane-Dialog-' { [HiddenDesktop027]::Run((Join-Path $out 'FolderJumpTests.exe'),$arguments,$repo,$timeout) }
Get-Content -LiteralPath $log
if($code -ne 0){throw "Folder jump tests failed: $code"}
