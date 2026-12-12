param([ValidateSet('jit','aot')][string]$Mode='jit',[switch]$HiddenChild,[string]$RunDirectory)
# 计时：PANE_FROST_KIND 设为 card 或 menu，PANE_FROST_TRACE 指向输出 CSV；每次用一个新演示进程。
# 逐帧检查时另设 PANE_FROST_FRAMES 为 BGRA 输出路径。窗口移在虚拟桌面外，采样尺寸 480 × 340，60 fps。
$ErrorActionPreference='Stop'
$repo=(Resolve-Path "$PSScriptRoot/../..").Path
Add-Type -Path "$repo/experiments/027-idle/HiddenDesktop.cs"
if (!$HiddenChild) {
    . "$repo/scripts/remove-tree.ps1"
    $scriptPath=$PSCommandPath
    Invoke-PaneTemporaryScope 'Pane-library-blur-' {
        $arguments=@('-NoProfile','-STA','-File',$scriptPath,'-Mode',$Mode,'-HiddenChild','-RunDirectory',$env:TEMP)
        if ($env:PANE_FROST_FRAMES -and $env:PANE_FROST_TRACE) {
            & powershell.exe @arguments
            $code=$LASTEXITCODE
        } else {
            $code=[HiddenDesktop027]::Run((Get-Command powershell.exe).Source,$arguments,$repo,90000)
        }
        Get-Content -LiteralPath (Join-Path $env:TEMP 'result.txt') -Encoding UTF8
        if ($code) { throw "Library blur probe failed ($code)" }
    }
    return
}
$offscreen=$env:PANE_FROST_FRAMES -and $env:PANE_FROST_TRACE
if (!$offscreen) { [HiddenDesktop027]::Require() }
. "$repo/src/Pane.App/scripts/common.ps1"
Add-Type -AssemblyName System.Windows.Forms
Add-Type -Name BlurWindow -Namespace PaneTest -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32")] public static extern System.IntPtr SetActiveWindow(System.IntPtr window);
[System.Runtime.InteropServices.DllImport("user32")] public static extern bool ShowWindow(System.IntPtr window, int command);
'@
$receiver=New-Object Windows.Forms.Form
$receiver.FormBorderStyle='None'
$receiver.StartPosition='Manual'
$receiver.Bounds=[Windows.Forms.SystemInformation]::VirtualScreen
$script:received=0
$receiver.Add_MouseDown({ $script:received++; [void][PaneTest.BlurWindow]::SetActiveWindow($receiver.Handle) })
$prefix=Join-Path $RunDirectory 'panel'
$report=Join-Path $RunDirectory 'result.txt'
$process=$null
try {
    if (!$offscreen) {
        $receiver.Show()
        [void][PaneTest.BlurWindow]::ShowWindow($receiver.Handle,5)
    }
    $env:PANE_VERIFY='0'
    $env:PANE_OBSERVE='1'
    $env:PANE_MEMORY_STARTUP_LEVEL='0'
    $env:PANE_BIN_DIR=Join-Path $repo 'src/Pane.App/bin'
    $data=New-Item -ItemType Directory (Join-Path $RunDirectory 'data')
    $modules=@{launcher=$true; 'app-library'=$true}
    foreach ($id in 'gestures','super-panel','clipboard','rename','ai','translation','cloud','folder-jump','power-timer','memo','words','screenshot') {
        $modules[$id]=$false
    }
    $glass=@{TintOpacity=.2; LuminosityOpacity=.2; Saturation=1; Highlight=.5; Shadow=.5; ExtraBlur=0}
    $key=@{Modifiers='Ctrl, Alt, Shift'; VirtualKey=134}
    $settings=@{Version=1; Modules=$modules; General=@{ShowTrayIcon=$false; Theme='Light'; AccentColor='#FF5874C9'; PanelRadius=20; MotionSpeed=1; GlassLight=$glass; GlassDark=$glass}; Launcher=@{Hotkey=$key}; Clipboard=@{Hotkey=$key}; Update=@{AutoUpdate=$false}}
    $folder=@{Id='folder:pane'; Name='Pane'; Items=@('recent-files'); Auto=$false}
    $settings.AppLibrary=@{Layout=@{Folders=@($folder); Order=@($folder.Id); Hidden=@(); Dissolved=@()}}
    if ($env:PANE_FROST_TRACE) { $settings.AppLibrary.Arrange='Custom' }
    [IO.File]::WriteAllText((Join-Path $data.FullName 'settings.json'),($settings | ConvertTo-Json -Depth 8))
    $measure=![string]::IsNullOrEmpty($env:PANE_FROST_TRACE)
    $process=Start-Pane $Mode $prefix $measure $data.FullName
    Wait-Ready $process $prefix
    $ready=[IO.File]::ReadAllText("$prefix.ready")
    if ($ready -notmatch "demo=$([int]$measure);hotkeys=0;tray=0" -or $ready -notmatch 'mousehook=0;keyhook=0' -or $ready -notmatch 'clipboard=False;') {
        throw 'Expected an isolated instance with no global services'
    }
    [IO.File]::WriteAllText("$prefix.app-library-blur-probe",$receiver.Handle.ToInt64().ToString())
    $until=[DateTime]::UtcNow.AddSeconds(35)
    while (!(Test-Path -LiteralPath "$prefix.app-library-blur-result")) {
        if (Test-Path -LiteralPath "$prefix.error") { throw [IO.File]::ReadAllText("$prefix.error") }
        if ($process.HasExited) { throw "Pane exited with code $($process.ExitCode) before reporting the result" }
        if ([DateTime]::UtcNow -gt $until) { throw "Library blur probe timed out (receiver.mouseDown=$script:received)" }
        [Windows.Forms.Application]::DoEvents()
        Start-Sleep -Milliseconds 5
    }
    if (!$measure -and $script:received -ne 1) { throw "Expected one outside mouse press, received $script:received" }
    [IO.File]::WriteAllText($report,"PASS $Mode "+[IO.File]::ReadAllText("$prefix.app-library-blur-result")+" receiver.mouseDown=$script:received")
} catch {
    [IO.File]::WriteAllText($report,$_.Exception.Message)
    throw
} finally {
    try { Stop-Pane $process $prefix } finally { $receiver.Dispose() }
}
