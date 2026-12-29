param([ValidateSet('jit','aot')][string]$Mode='jit',[switch]$HiddenChild,[string]$RunDirectory,[string]$Shots)
# 录入 Win 组合键（issue 148）、编辑搜索站点（issue 147）、应用库里的 Win 键选项（issue 152）：隐藏桌面 + 演示实例，不发系统输入。
# -Shots 指定目录时，把设置页画面存成 PNG 供核对。
$ErrorActionPreference='Stop'
$repo=(Resolve-Path "$PSScriptRoot/../..").Path
Add-Type -Path "$repo/experiments/027-idle/HiddenDesktop.cs"
if (!$HiddenChild) {
    . "$repo/scripts/remove-tree.ps1"
    $scriptPath=$PSCommandPath
    Invoke-PaneTemporaryScope 'Pane-hotkey-record-' {
        $code=[HiddenDesktop027]::Run((Get-Command powershell.exe).Source,@('-NoProfile','-ExecutionPolicy','Bypass','-File',$scriptPath,'-Mode',$Mode,'-HiddenChild','-RunDirectory',$env:TEMP),$repo,90000)
        $result=Join-Path $env:TEMP 'result.txt'
        if (Test-Path -LiteralPath $result) { Get-Content -LiteralPath $result -Encoding UTF8 }
        if ($Shots) {
            Add-Type -AssemblyName System.Drawing
            New-Item -ItemType Directory -Force $Shots | Out-Null
            foreach ($file in Get-ChildItem $env:TEMP -Filter '*.bgra') {
                if ($file.BaseName -notmatch '^(.+)-(\d+)x(\d+)$') { continue }
                $bitmap=[Drawing.Bitmap]::new([int]$Matches[2],[int]$Matches[3],[Drawing.Imaging.PixelFormat]::Format32bppRgb)
                $area=$bitmap.LockBits([Drawing.Rectangle]::new(0,0,$bitmap.Width,$bitmap.Height),'WriteOnly',$bitmap.PixelFormat)
                $bytes=[IO.File]::ReadAllBytes($file.FullName)
                [Runtime.InteropServices.Marshal]::Copy($bytes,0,$area.Scan0,$bytes.Length)
                $bitmap.UnlockBits($area)
                $bitmap.Save((Join-Path $Shots ($Matches[1]+'.png')),[Drawing.Imaging.ImageFormat]::Png)
                $bitmap.Dispose()
            }
        }
        if ($code) { throw "Hotkey record probe failed ($code)" }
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
    $modules=@{launcher=$true; 'app-library'=$true}
    foreach ($id in 'ai','translation','gestures','super-panel','clipboard','rename','folder-jump','power-timer','memo','words','screenshot','json','cloud') { $modules[$id]=$false }
    $glass=@{TintOpacity=.2; LuminosityOpacity=.2; Saturation=1; Highlight=.5; Shadow=.5; ExtraBlur=0}
    $settings=@{Version=1; Modules=$modules; General=@{ShowTrayIcon=$false; Theme='Light'; AccentColor='#FF5874C9'; PanelRadius=20; MotionSpeed=1; GlassLight=$glass; GlassDark=$glass}; Launcher=@{Hotkey=@{Modifiers='Ctrl, Alt, Shift'; VirtualKey=134}}; Clipboard=@{Hotkey=@{Modifiers='Ctrl, Alt, Shift'; VirtualKey=135}}; Update=@{AutoUpdate=$false}}
    $data=New-Item -ItemType Directory (Join-Path $RunDirectory 'data')
    [IO.File]::WriteAllText((Join-Path $data.FullName 'settings.json'),($settings | ConvertTo-Json -Depth 8))
    $process=Start-Pane $Mode $prefix $true $data.FullName
    Wait-Ready $process $prefix
    if (Get-ChildItem $data.FullName -Filter '*.bad-*') { throw '设置文件无效' }
    Send-Control $process $prefix 'hotkey-record-probe' 'hotkey-record-result' $RunDirectory 60 | Out-Null
    $text=[IO.File]::ReadAllText("$prefix.hotkey-record-result")
    [IO.File]::WriteAllText($report,$text,[Text.UTF8Encoding]::new($false))
    if ($text -match '(?m)^FAIL') { $code=1 }
} catch { [IO.File]::AppendAllText($report,"$_`r`n",[Text.UTF8Encoding]::new($false)); $code=1 }
finally { try { if ($process) { Stop-Pane $process $prefix } } catch { [IO.File]::AppendAllText($report,"$_`r`n",[Text.UTF8Encoding]::new($false)); $code=1 } }
exit $code
