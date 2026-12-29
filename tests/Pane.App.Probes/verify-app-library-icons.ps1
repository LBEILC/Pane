param([ValidateSet('jit','aot')][string]$Mode='jit',[switch]$HiddenChild,[string]$RunDirectory)
# 应用库打开时图标和面板一起出现（issue 152）：隐藏桌面 + 演示实例，366 个合成应用和生成的 PNG，不扫描本机程序。
$ErrorActionPreference='Stop'
$repo=(Resolve-Path "$PSScriptRoot/../..").Path
Add-Type -Path "$repo/experiments/027-idle/HiddenDesktop.cs"
if (!$HiddenChild) {
    . "$repo/scripts/remove-tree.ps1"
    $scriptPath=$PSCommandPath
    Invoke-PaneTemporaryScope 'Pane-library-icons-' {
        $code=[HiddenDesktop027]::Run((Get-Command powershell.exe).Source,@('-NoProfile','-ExecutionPolicy','Bypass','-File',$scriptPath,'-Mode',$Mode,'-HiddenChild','-RunDirectory',$env:TEMP),$repo,90000)
        $result=Join-Path $env:TEMP 'result.txt'
        if (Test-Path -LiteralPath $result) { Get-Content -LiteralPath $result -Encoding UTF8 }
        if ($code) { throw "App library icons probe failed ($code)" }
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
    Add-Type -AssemblyName System.Drawing
    $icons=New-Item -ItemType Directory (Join-Path $RunDirectory 'icons')
    foreach ($i in 0..365) {
        $bitmap=[Drawing.Bitmap]::new(256,256); $graphics=[Drawing.Graphics]::FromImage($bitmap)
        $brush=[Drawing.Drawing2D.LinearGradientBrush]::new([Drawing.Rectangle]::new(0,0,256,256),[Drawing.Color]::FromArgb(($i*73)%256,($i*37)%256,200),[Drawing.Color]::FromArgb(40,($i*11)%256,($i*29)%256),45)
        $graphics.FillEllipse($brush,8,8,240,240)
        $bitmap.Save((Join-Path $icons.FullName ('{0:D3}.png' -f $i)),[Drawing.Imaging.ImageFormat]::Png)
        $brush.Dispose(); $graphics.Dispose(); $bitmap.Dispose()
    }
    $process=Start-Pane $Mode $prefix $true $data.FullName
    Wait-Ready $process $prefix
    if (Get-ChildItem $data.FullName -Filter '*.bad-*') { throw '设置文件无效' }
    Send-Control $process $prefix 'app-library-icons-probe' 'app-library-icons-result' $icons.FullName 70 | Out-Null
    $text=[IO.File]::ReadAllText("$prefix.app-library-icons-result")
    [IO.File]::WriteAllText($report,$text,[Text.UTF8Encoding]::new($false))
    if ($text -match '(?m)^FAIL') { $code=1 }
} catch { [IO.File]::AppendAllText($report,"$_`r`n",[Text.UTF8Encoding]::new($false)); $code=1 }
finally { try { if ($process) { Stop-Pane $process $prefix } } catch { [IO.File]::AppendAllText($report,"$_`r`n",[Text.UTF8Encoding]::new($false)); $code=1 } }
exit $code
