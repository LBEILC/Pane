param([ValidateSet('jit','aot')][string]$Mode='jit',[switch]$HiddenChild)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path "$PSScriptRoot/../..").Path
Add-Type -Path "$repo/experiments/027-idle/HiddenDesktop.cs"
if (!$HiddenChild) {
    . "$repo/scripts/remove-tree.ps1"
    $scriptPath=$PSCommandPath
    Invoke-PaneTemporaryScope 'Pane-Peek-' {
        $argsList=@('-NoProfile','-File',$scriptPath,'-Mode',$Mode,'-HiddenChild')
        $code=[HiddenDesktop027]::Run((Get-Command powershell.exe).Source,$argsList,$repo,150000)
        foreach ($file in 'probe.peek-result','probe.error','runner-error') {
            $path=Join-Path $env:TEMP $file
            if (Test-Path -LiteralPath $path) { Get-Content -Encoding UTF8 -LiteralPath $path }
        }
        if ($code) { throw "Peek probe failed ($code)" }
    }
    return
}
[HiddenDesktop027]::Require()
. "$repo/src/Pane.App/scripts/common.ps1"
$env:PANE_BIN_DIR="$repo/src/Pane.App/bin"
$env:PANE_DESIGN_OCR='ready'
$prefix=Join-Path $env:TEMP 'probe'
$p=$null
try {
    $p=Start-Pane $Mode $prefix $true
    Wait-Ready $p $prefix
    if ([IO.File]::ReadAllText("$prefix.ready") -notmatch 'demo=1;hotkeys=0;tray=0') { throw 'Expected isolated demo instance' }
    Send-Control $p $prefix 'peek-probe' 'peek-result' '' 100
} catch {
    [IO.File]::WriteAllText((Join-Path $env:TEMP 'runner-error'),$_.Exception.Message)
    throw
} finally { if ($p) { try { Stop-Pane $p $prefix } finally { $p.Dispose() } } }
