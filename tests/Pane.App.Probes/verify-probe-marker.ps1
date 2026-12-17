# 只操作本轮临时文件，不启动应用。
$ErrorActionPreference='Stop'
. "$PSScriptRoot/probe-marker.ps1"
. "$PSScriptRoot/../../scripts/remove-tree.ps1"
Invoke-PaneTemporaryScope 'Pane-marker-' {
    $path=Join-Path $env:TEMP 'run-7.ready'
    $valid='pid=7;prepared=1;demo=1;hotkeys=0;tray=0;theme=Light;mousehook=0;keyhook=0;clipboard=False;'
    [IO.File]::WriteAllText($path,$valid)
    $file=[IO.File]::Open($path,'Open','Write','None')
    $worker=[PowerShell]::Create()
    try {
        # 用同进程的独立运行空间延迟关句柄，保证首次读时锁已取得。
        [void]$worker.AddScript('param($file) Start-Sleep -Milliseconds 120; $file.Dispose()').AddArgument($file)
        $pending=$worker.BeginInvoke()
        Assert-ProbeDemoReady $path
        [void]$worker.EndInvoke($pending)
        Write-Output 'PASS lock released'
    } finally { $worker.Dispose(); $file.Dispose() }

    foreach ($code in 32,33) {
        $file=if ($code -eq 32) { [IO.File]::Open($path,'Open','Write','None') } else { [IO.File]::OpenRead($path) }
        try {
            if ($code -eq 33) { $file.Lock(0,4) }
            $clock=[Diagnostics.Stopwatch]::StartNew()
            try { Read-ProbeMarker $path -TimeoutMs 60; throw 'Locked marker accepted' }
            catch [TimeoutException] {
                if ($clock.ElapsedMilliseconds -lt 60 -or !$_.Exception.Message.Contains($path) -or
                    ($_.Exception.GetBaseException().HResult -band 0xffff) -ne $code) { throw }
                Write-Output "PASS timeout Win32 $code $($clock.ElapsedMilliseconds) ms"
            }
        } finally { $file.Dispose() }
        Assert-ProbeDemoReady $path
    }
    foreach ($bad in '', 'demo=1;hotkeys=0;tray=0;', $valid.Replace('demo=1','demo=0'),
        $valid.Replace('tray=0','tray=01'), $valid.Replace('mousehook=0','mousehook=1'),
        $valid.Replace('keyhook=0','keyhook=1'), $valid.Replace('clipboard=False','clipboard=True')) {
        [IO.File]::WriteAllText($path,$bad)
        try { Assert-ProbeDemoReady $path; throw 'Invalid marker accepted' }
        catch { if ($_.Exception.Message -notlike 'Expected an isolated demo instance:*') { throw } }
    }
    Write-Output 'PASS invalid markers'
    try { Read-ProbeMarker "$path.missing"; throw 'Missing marker accepted' }
    catch [IO.FileNotFoundException] { Write-Output 'PASS missing file' }
}
