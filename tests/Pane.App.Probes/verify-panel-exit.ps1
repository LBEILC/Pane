param([ValidateSet('jit','aot')][string]$Mode='jit',[ValidateRange(1,100)][int]$Runs=20,[switch]$HiddenChild)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path "$PSScriptRoot/../..").Path
Add-Type -Path "$repo/experiments/027-idle/HiddenDesktop.cs"
if (!$HiddenChild) {
    . "$repo/scripts/remove-tree.ps1"
    $scriptPath=$PSCommandPath
    Invoke-PaneTemporaryScope 'Pane-panel-exit-' {
        $arguments=@('-NoProfile','-File',$scriptPath,'-Mode',$Mode,'-Runs',[string]$Runs,'-HiddenChild')
        $code=[HiddenDesktop027]::Run((Get-Command powershell.exe).Source,$arguments,$repo,(60000+$Runs*60000))
        Get-Content -Encoding UTF8 -LiteralPath (Join-Path $env:TEMP 'result.txt')
        if ($code) { throw "Panel exit probe failed ($code)" }
    }
    return
}
[HiddenDesktop027]::Require()
. "$repo/src/Pane.App/scripts/common.ps1"
$env:PANE_BIN_DIR=Join-Path $repo 'src/Pane.App/bin'
$env:PANE_DATA_DIR=Join-Path $env:TEMP 'data'
$env:PANE_INSTANCE=Join-Path $env:TEMP 'instance'
$env:PANE_DEMO='1'
$exe=Join-Path $env:PANE_BIN_DIR "$Mode/Pane.App.exe"
$sha=[Security.Cryptography.SHA256]::Create()
try {
    # SingleInstance 的开发实例键。仅打开已存在的互斥锁，绝不代主进程创建。
    $identity=[Text.Encoding]::UTF8.GetBytes([Environment]::UserName+'|development|'+$env:PANE_INSTANCE)
    $digest=[BitConverter]::ToString($sha.ComputeHash($identity)).Replace('-','')
    $instanceLock='Local\Pane-'+$digest.Substring(0,24)
} finally { $sha.Dispose() }
$report=Join-Path $env:TEMP 'result.txt'
$encoding=[Text.UTF8Encoding]::new($false)
function Report([string]$line) { [IO.File]::AppendAllText($report,$line+[Environment]::NewLine,$encoding) }

try {
    for ($i=1; $i -le $Runs; $i++) {
        $prefix=Join-Path $env:TEMP "run-$i"
        $env:PANE_RESULT=$prefix
        $scenario=@('close','startup','natural')[($i-1)%3]
        $app=Start-Process -FilePath $exe -WindowStyle Hidden -PassThru
        $client=$null
        try {
            if ($scenario -eq 'startup') {
                # 主实例刚取得互斥锁即可启动客户端，无需等待 XAML 或管道就绪。
                $deadline=[DateTime]::UtcNow.AddSeconds(10)
                $mutex=$null
                while (![Threading.Mutex]::TryOpenExisting($instanceLock,[ref]$mutex)) {
                    if ($app.HasExited -or [DateTime]::UtcNow -gt $deadline) { throw 'Startup did not acquire instance lock' }
                    Start-Sleep -Milliseconds 5
                }
                $mutex.Dispose()
            } else {
                Wait-Ready $app $prefix
                if ([IO.File]::ReadAllText("$prefix.ready") -notmatch 'demo=1;hotkeys=0;tray=0') { throw 'Expected demo with no hotkeys or tray' }
                Send-Control $app $prefix 'show-launcher' 'shown-launcher'
                Send-Control $app $prefix 'show-settings' 'shown-settings'
                Send-Control $app $prefix 'arm-panel-exit' 'exit-armed' $scenario
            }
            $client=Start-Process -FilePath $exe -ArgumentList @('--exit') -WindowStyle Hidden -PassThru
            if (!$client.WaitForExit(15000) -or !$app.WaitForExit(5000)) { throw "Exit timed out (run $i)" }
            if (Test-Path -LiteralPath "$prefix.error") {
                throw ("Exit failed (run $i, client={0}, app=0x{1:X8}): {2}" -f $client.ExitCode,$app.ExitCode,[IO.File]::ReadAllText("$prefix.error"))
            }
            if ($client.ExitCode -ne 0 -or $app.ExitCode -ne 0) { throw "Exit failed (run $i, client=$($client.ExitCode), app=$($app.ExitCode))" }
            Stop-Pane $app $prefix
            if ($scenario -ne 'startup') {
                $states=[IO.File]::ReadAllText("$prefix.exit-states")
                $messages=[IO.File]::ReadAllLines("$prefix.exit-messages") -join ','
                $expectedStates='enter=True;fade=True;hidden=True'
                if ($scenario -eq 'close') { $expectedStates+=';closed=True' }
                if ($states -ne $expectedStates -or $messages -ne '0002,0082') { throw "Unexpected shutdown: $states $messages" }
            }
            if ((Get-ChildItem "$env:PANE_DATA_DIR/logs/crash-*.txt" -ErrorAction SilentlyContinue) -or
                (Test-Path "$env:PANE_DATA_DIR/logs/running-session")) { throw 'Unexpected crash record' }
            Report "PASS $Mode $i $scenario"
        } finally {
            foreach ($process in $client,$app) {
                if ($process) { try { Stop-PaneFixtureProcess $process } finally { $process.Dispose() } }
            }
        }
    }
} catch { Report $_.Exception.ToString(); throw }
