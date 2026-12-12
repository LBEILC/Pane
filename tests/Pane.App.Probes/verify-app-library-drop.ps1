param(
    [ValidateSet('jit','aot')][string]$Mode='jit',
    [ValidateSet('reorder','alpha','cancel','lost','into','merge','out','card','press','redrag','close','dissolve','ungroup')]
    [string[]]$Kind=@('reorder','alpha','cancel','lost','into','merge','out','card','press','redrag','close','dissolve','ungroup'),
    [string]$SheetDirectory
)
# 每个落点独占一个演示进程和数据目录。可选拼图中的数字为相对松手的毫秒数。
$ErrorActionPreference='Stop'
$repo=(Resolve-Path "$PSScriptRoot/../..").Path
. "$repo/src/Pane.App/scripts/common.ps1"

# 标记在写入方关文件前就可能被 Wait-Ready 看见，等写入句柄释放再读完整内容。
function Read-DropMarker([string]$Path) {
    $until=[DateTime]::UtcNow.AddSeconds(2)
    while ($true) {
        try { return [IO.File]::ReadAllText($Path) }
        catch [IO.IOException] {
            $code=$_.Exception.GetBaseException().HResult -band 0xffff
            if ($code -notin 32,33 -or [DateTime]::UtcNow -ge $until) { throw }
            Start-Sleep -Milliseconds 10
        }
    }
}

function Write-DropSheet([string]$Prefix,[string]$Path) {
    $lines=[IO.File]::ReadAllLines("$Prefix.csv")
    $width,$height=[int[]]$lines[0].Split(',')
    $count=$lines.Length-1
    $cols=[Math]::Min(4,$count)
    $sheet=[Drawing.Bitmap]::new($cols*$width,[int][Math]::Ceiling($count/$cols)*($height+20))
    $stream=[IO.File]::OpenRead("$Prefix.bgra")
    $graphics=[Drawing.Graphics]::FromImage($sheet)
    try {
        $graphics.Clear([Drawing.Color]::White)
        $bytes=[byte[]]::new($width*$height*4)
        for ($i=0;$i -lt $count;$i++) {
            if ($stream.Read($bytes,0,$bytes.Length) -ne $bytes.Length) { throw 'Incomplete capture' }
            $frame=[Drawing.Bitmap]::new($width,$height,[Drawing.Imaging.PixelFormat]::Format32bppRgb)
            try {
                $bits=$frame.LockBits([Drawing.Rectangle]::new(0,0,$width,$height),'WriteOnly',$frame.PixelFormat)
                try { [Runtime.InteropServices.Marshal]::Copy($bytes,0,$bits.Scan0,$bytes.Length) } finally { $frame.UnlockBits($bits) }
                $x=($i%$cols)*$width
                $y=[int][Math]::Floor($i/$cols)*($height+20)
                $graphics.DrawImageUnscaled($frame,$x,($y+20))
                $graphics.DrawString(($lines[$i+1]+' ms'),[Drawing.SystemFonts]::DefaultFont,[Drawing.Brushes]::Black,$x,$y)
            } finally { $frame.Dispose() }
        }
        $sheet.Save($Path,[Drawing.Imaging.ImageFormat]::Png)
    } finally { $graphics.Dispose(); $stream.Dispose(); $sheet.Dispose() }
}

if ($SheetDirectory) {
    Add-Type -AssemblyName System.Drawing
    $SheetDirectory=(New-Item -Force -ItemType Directory -Path $SheetDirectory).FullName
}
$settings=@{
    Version=1; General=@{ShowTrayIcon=$false; Theme='Light'; MotionSpeed=1}
    AppLibrary=@{Arrange='Custom'}; Update=@{AutoUpdate=$false}; Modules=@{launcher=$true; 'app-library'=$true}
}
foreach ($id in 'gestures','super-panel','clipboard','rename','ai','translation','cloud','folder-jump','power-timer','memo','words','screenshot') {
    $settings.Modules[$id]=$false
}
$variables=@{
    PANE_VERIFY='0'; PANE_OBSERVE='1'; PANE_MEMORY_STARTUP_LEVEL='0'; PANE_BIN_DIR=(Join-Path $repo 'src/Pane.App/bin')
    PANE_FROST_KIND=''; PANE_DESIGN_APPLIBRARY=''; PANE_DROP_SHEET=([int][bool]$SheetDirectory).ToString()
}
$saved=@{}
$failures=@()
try {
    foreach ($name in $variables.Keys) {
        $saved[$name]=[Environment]::GetEnvironmentVariable($name)
        [Environment]::SetEnvironmentVariable($name,$variables[$name])
    }
    foreach ($case in $Kind) {
        $env:PANE_FROST_KIND="drop:$case"
        try {
            Invoke-PaneTemporaryScope 'Pane-library-drop-' {
                $prefix=Join-Path $env:TEMP 'panel'
                $data=New-Item -ItemType Directory (Join-Path $env:TEMP 'data')
                [IO.File]::WriteAllText((Join-Path $data.FullName 'settings.json'),($settings | ConvertTo-Json -Depth 6))
                $process=Start-Pane $Mode $prefix $true $data.FullName
                try {
                    Wait-Ready $process $prefix
                    $ready=Read-DropMarker "$prefix.ready"
                    if ($ready -notmatch 'demo=1;hotkeys=0;tray=0' -or $ready -notmatch 'mousehook=0;keyhook=0' -or $ready -notmatch 'clipboard=False;') {
                        throw "Expected an isolated demo instance: $ready"
                    }
                    Send-Control $process $prefix 'app-library-blur-probe' 'app-library-blur-result' '0'
                    $result=Read-DropMarker "$prefix.app-library-blur-result"
                    if (!$result.StartsWith("$case ")) { throw "Unexpected probe result: $result" }
                    Write-Output "PASS $Mode $result"
                } finally {
                    try { Stop-Pane $process $prefix } finally {
                        if ($SheetDirectory) {
                            foreach ($i in 0,1) {
                                if (Test-Path -LiteralPath "$prefix.$i.csv") {
                                    Write-DropSheet "$prefix.$i" (Join-Path $SheetDirectory "$Mode-$case-$i.png")
                                }
                            }
                        }
                    }
                }
            }
        } catch {
            $failures+="$Mode $case - $($_.Exception.Message)"
            Write-Warning $failures[-1]
        }
    }
} finally {
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name,$saved[$name]) }
}
if ($failures.Count) { throw ($failures -join [Environment]::NewLine) }
