# Wait-Ready 只确认文件已经出现。写入方尚未关句柄时，限时等待共享冲突或字节范围锁解除。
function Read-ProbeMarker([string]$Path,[ValidateRange(1,60000)][int]$TimeoutMs=2000) {
    $clock=[Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        try { return [IO.File]::ReadAllText($Path) }
        catch [IO.IOException] {
            $errorCode=$_.Exception.GetBaseException().HResult -band 0xffff
            if ($errorCode -notin 32,33) { throw }
            $remaining=$TimeoutMs-$clock.ElapsedMilliseconds
            if ($remaining -gt 0) { Start-Sleep -Milliseconds ([Math]::Min(10,[int]$remaining)) }
            if ($clock.ElapsedMilliseconds -ge $TimeoutMs) {
                throw [TimeoutException]::new("读取标记超时 ($TimeoutMs ms, Win32 $errorCode): $Path",$_.Exception)
            }
        }
    }
}

function Assert-ProbeDemoReady([string]$Path) {
    $ready=Read-ProbeMarker $Path
    if ($ready -cnotmatch '(?m)(^|;)demo=1;hotkeys=0;tray=0;' -or
        $ready -cnotmatch '(?m)(^|;)mousehook=0;keyhook=0;' -or
        $ready -cnotmatch '(?m)(^|;)clipboard=False;') {
        throw "Expected an isolated demo instance: $ready"
    }
}
