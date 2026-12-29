param([ValidateSet('jit','aot')][string]$Mode='jit',[switch]$HiddenChild,[string]$RunDirectory)
# 启动器卡片的 Ctrl+C（issue 145）：隐藏桌面 + 演示实例，固定源文和假译文，不联网、不读写系统剪贴板。
$ErrorActionPreference='Stop'
$repo=(Resolve-Path "$PSScriptRoot/../..").Path
Add-Type -Path "$repo/experiments/027-idle/HiddenDesktop.cs"
if (!$HiddenChild) {
    . "$repo/scripts/remove-tree.ps1"
    $scriptPath=$PSCommandPath
    Invoke-PaneTemporaryScope 'Pane-launcher-copy-' {
        $code=[HiddenDesktop027]::Run((Get-Command powershell.exe).Source,@('-NoProfile','-ExecutionPolicy','Bypass','-File',$scriptPath,'-Mode',$Mode,'-HiddenChild','-RunDirectory',$env:TEMP),$repo,90000)
        $result=Join-Path $env:TEMP 'result.txt'
        if (Test-Path -LiteralPath $result) { Get-Content -LiteralPath $result -Encoding UTF8 }
        if ($code) { throw "Launcher copy probe failed ($code)" }
    }
    return
}
[HiddenDesktop027]::Require()
. "$repo/src/Pane.App/scripts/common.ps1"
$report=Join-Path $RunDirectory 'result.txt'
$prefix=Join-Path $RunDirectory 'panel'
$process=$null
$code=0
try {
    $env:PANE_VERIFY='1'; $env:PANE_OBSERVE='1'; $env:PANE_DESIGN_TRANSLATE='ok'; $env:PANE_DESIGN_OPEN=''; $env:PANE_DESIGN_QUERY=''; $env:PANE_DESIGN_ATTACH=''
    $env:PANE_BIN_DIR=Join-Path $repo 'src/Pane.App/bin'
    $modules=@{launcher=$true; ai=$true; translation=$true}
    foreach ($id in 'app-library','gestures','super-panel','clipboard','rename','folder-jump','power-timer','memo','words','screenshot','json','cloud') { $modules[$id]=$false }
    $glass=@{TintOpacity=.2; LuminosityOpacity=.2; Saturation=1; Highlight=.5; Shadow=.5; ExtraBlur=0}
    $settings=@{Version=1; Modules=$modules; General=@{ShowTrayIcon=$false; Theme='Light'; AccentColor='#FF5874C9'; PanelRadius=20; MotionSpeed=1; GlassLight=$glass; GlassDark=$glass}; Launcher=@{Hotkey=@{Modifiers='Ctrl, Alt, Shift'; VirtualKey=134}}; Clipboard=@{Hotkey=@{Modifiers='Ctrl, Alt, Shift'; VirtualKey=135}}; Update=@{AutoUpdate=$false}}
    $data=New-Item -ItemType Directory (Join-Path $RunDirectory 'data')
    [IO.File]::WriteAllText((Join-Path $data.FullName 'settings.json'),($settings | ConvertTo-Json -Depth 8))
    $process=Start-Pane $Mode $prefix $true $data.FullName
    Wait-Ready $process $prefix
    if (Get-ChildItem $data.FullName -Filter '*.bad-*') { throw '设置文件无效' }
    Send-Control $process $prefix 'launcher-copy-probe' 'launcher-copy-result' '' 60 | Out-Null
    $text=[IO.File]::ReadAllText("$prefix.launcher-copy-result")
    [IO.File]::WriteAllText($report,$text,[Text.UTF8Encoding]::new($false))
    if ($text -match '(?m)^FAIL') { $code=1 }
} catch { [IO.File]::AppendAllText($report,"$_`r`n",[Text.UTF8Encoding]::new($false)); $code=1 }
finally { try { if ($process) { Stop-Pane $process $prefix } } catch { [IO.File]::AppendAllText($report,"$_`r`n",[Text.UTF8Encoding]::new($false)); $code=1 } }
exit $code
