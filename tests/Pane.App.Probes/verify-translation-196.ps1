param([switch]$HiddenChild, [string]$RunDirectory)
$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
Add-Type -Path (Join-Path $repo 'experiments/027-idle/HiddenDesktop.cs')
if (!$HiddenChild) {
    $parent = [IO.Path]::GetFullPath((Join-Path $repo 'out'))
    $dir = Join-Path $parent ('translation-test-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    try {
        $arguments = @('-NoProfile', '-File', $PSCommandPath, '-HiddenChild', '-RunDirectory', $dir)
        $code = [HiddenDesktop027]::Run((Get-Command powershell.exe).Source, $arguments, $repo, 120000)
        $report = Join-Path $dir 'result.txt'
        if (Test-Path -LiteralPath $report) { Get-Content -LiteralPath $report -Encoding UTF8 }
        if ($code -ne 0) { throw "Translation lifecycle probe failed: $code" }
    } finally {
        if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($dir)) -ne $parent) { throw 'Invalid test directory' }
        Remove-Item -LiteralPath $dir -Recurse -Force
    }
    return
}

[HiddenDesktop027]::Require()
. (Join-Path $repo 'src/Pane.App/scripts/common.ps1')
$env:PANE_BIN_DIR = Join-Path $repo 'src/Pane.App/bin'
$env:PANE_OBSERVE = '1'
$env:PANE_VERIFY = '1'
$env:PANE_DESIGN_OPEN = 'pin-translate'
$env:PANE_DESIGN_TRANSLATE = 'ok'
$prefix = Join-Path $RunDirectory 'probe'
$data = Join-Path $RunDirectory 'data'
New-Item -ItemType Directory -Path $data | Out-Null
$glass = @{ TintOpacity=.2; LuminosityOpacity=.2; Saturation=1; Highlight=.5; Shadow=.5; ExtraBlur=0 }
$modules = @{ ai=$false; translation=$true; screenshot=$true }
foreach ($id in 'clipboard','gestures','launcher','super-panel','folder-jump','rename','power-timer','cloud','memo','words') { $modules[$id]=$false }
$settings = @{ Version=1; Modules=$modules; General=@{ StartWithWindows=$false; ShowTrayIcon=$false; Theme='Light'; AccentColor='#FF5874C9'; PanelRadius=20; MotionSpeed=1; GlassLight=$glass; GlassDark=$glass };
    Launcher=@{Hotkey=@{Modifiers='Ctrl, Alt, Shift'; VirtualKey=134}}; Clipboard=@{Hotkey=@{Modifiers='Ctrl, Alt, Shift'; VirtualKey=133}}; Update=@{AutoUpdate=$false} }
[IO.File]::WriteAllText((Join-Path $data 'settings.json'), ($settings | ConvertTo-Json -Depth 8))
$process = $null
$report = Join-Path $RunDirectory 'result.txt'
try {
    $process = Start-Pane 'jit' $prefix $true $data
    Wait-Ready $process $prefix
    $end = [DateTime]::UtcNow.AddSeconds(20)
    do {
        Send-Control $process $prefix 'module-status' 'module-status-result'
        $status = [IO.File]::ReadAllText("$prefix.module-status-result")
        if ($status -match ';pinTranslation=Shown;') { break }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $end)
    if ($status -notmatch ';translator=True;pinTranslation=Shown;') { throw "Expected translated pin: $status" }
    Send-Control $process $prefix 'module-open' 'module-open-result' 'translation'
    if ([IO.File]::ReadAllText("$prefix.module-open-result") -notmatch ';secondary=Translate;') { throw 'Missing translation window' }
    Send-Control $process $prefix 'module-set' 'module-set-result' 'translation=0'
    $after = [IO.File]::ReadAllText("$prefix.module-set-result")
    if ($after -notmatch ';secondary=;translator=False;pinTranslation=None;') { throw "Translation disable failed: $after" }
    [IO.File]::WriteAllText($report, 'PASS translation lifecycle: window=closed; originalPin=1; translationLayer=None; translator=null; hiddenDesktop=1')
} catch {
    [IO.File]::WriteAllText($report, $_.ToString())
    throw
} finally {
    if ($process) { try { Stop-Pane $process $prefix } finally { $process.Dispose() } }
}
