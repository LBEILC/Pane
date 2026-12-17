param(
    [ValidateSet('jit','aot')][string]$Mode='jit',
    [ValidateSet('Dark','Light')][string]$Theme='Dark',
    [string]$EvidenceDirectory,
    [switch]$AnalyzeOnly,
    [switch]$RefreshOnly,
    [switch]$Transitions,
    [switch]$RequireBlur
)
# 只对新建的演示实例做窗口捕获。默认保留基线证据，加 -RequireBlur 后卡外清晰边缘也作为失败。
# 已有证据可用 -AnalyzeOnly -EvidenceDirectory 目录 重新分析，原始 BGRA 不改。青框为卡片，橙框为菜单。
$ErrorActionPreference='Stop'
if ($RefreshOnly -and ($Transitions -or $RequireBlur)) { throw 'Run -RefreshOnly separately from -RequireBlur or -Transitions' }
$repo=(Resolve-Path "$PSScriptRoot/../..").Path
. "$repo/src/Pane.App/scripts/common.ps1"
. "$PSScriptRoot/probe-marker.ps1"
function Invoke-FolderMenuSample([string]$dest) {
    $settings=@{
        Version=1; General=@{ShowTrayIcon=$false; Theme=$Theme; MotionSpeed=1}
        Update=@{AutoUpdate=$false}; Modules=@{launcher=$true; 'app-library'=$true}
    }
    foreach ($id in 'gestures','super-panel','clipboard','rename','ai','translation','cloud','folder-jump','power-timer','memo','words','screenshot') {
        $settings.Modules[$id]=$false
    }
    $variables=@{
        PANE_VERIFY='0'; PANE_OBSERVE='1'; PANE_MEMORY_STARTUP_LEVEL='0'; PANE_BIN_DIR=(Join-Path $repo 'src/Pane.App/bin')
        PANE_FROST_KIND='folder-menu'; PANE_DESIGN_APPLIBRARY=''; PANE_THEME=$Theme
        PANE_FROST_MOTION=([int][bool]$Transitions).ToString()
        PANE_FROST_REFRESH_ONLY=([int][bool]$RefreshOnly).ToString()
    }
    $saved=@{}
    try {
        foreach ($name in $variables.Keys) {
            $saved[$name]=[Environment]::GetEnvironmentVariable($name)
            [Environment]::SetEnvironmentVariable($name,$variables[$name])
        }
        Invoke-PaneTemporaryScope 'Pane-folder-menu-' {
            $prefix=Join-Path $env:TEMP 'panel'
            $data=New-Item -ItemType Directory (Join-Path $env:TEMP 'data')
            [IO.File]::WriteAllText((Join-Path $data.FullName 'settings.json'),($settings | ConvertTo-Json -Depth 6))
            $process=Start-Pane $Mode $prefix $true $data.FullName
            try {
                Wait-Ready $process $prefix
                Assert-ProbeDemoReady "$prefix.ready"
                Send-Control $process $prefix 'theme' 'theme-applied' $Theme
                Send-Control $process $prefix 'app-library-blur-probe' 'app-library-blur-result' '0' 90
                if ((Read-ProbeMarker "$prefix.app-library-blur-result") -ne 'frost=folder-menu') { throw 'Unexpected result' }
            } finally {
                try { Stop-Pane $process $prefix } finally {
                    Get-ChildItem -LiteralPath $env:TEMP -File -Filter 'panel.*' |
                        Where-Object Name -Match '\.(bgra|csv|environment\.txt|stopped|error)$' |
                        Copy-Item -Destination $dest
                }
            }
        }
    } finally {
        foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name,$saved[$name]) }
    }
}

if ($AnalyzeOnly) {
    if (!$EvidenceDirectory -or !$PSBoundParameters.ContainsKey('Theme')) { throw 'Specify -Theme and an existing evidence directory' }
    $dest=(Resolve-Path -LiteralPath $EvidenceDirectory).Path
} else {
    if (!$EvidenceDirectory) { $EvidenceDirectory=Join-Path $repo "out/folder-menu/$Mode-$Theme-$([Guid]::NewGuid().ToString('N'))" }
    $dest=(New-Item -ItemType Directory -Path $EvidenceDirectory).FullName
    Invoke-FolderMenuSample $dest
}
$environment=Get-Content -LiteralPath "$dest/panel.environment.txt" -Raw -Encoding UTF8
if ($environment -notmatch "(^| )theme=$Theme( |$)") { throw "Expected $Theme, got $environment" }
Write-Output $dest
if ($RefreshOnly) {
    Write-Output $environment
    $trace=Import-Csv -LiteralPath "$dest/panel.events.csv" -Encoding UTF8
    if ((Test-Path -LiteralPath "$dest/panel.error") -or !($trace | Where-Object event -eq 'closed.ready')) { throw 'Incomplete refresh probe' }
    foreach ($phase in 'refresh-menu','refresh-sub') {
        if (!($trace | Where-Object { $_.case -eq $phase -and $_.event -eq 'preserved' })) { throw "Menu lost during $phase" }
        Write-Output "PASS $phase"
    }
    return
}

# 对开合前后同一位置的强边缘取有符号对比度比值中位数。仅着色时应约为 1 - 0.72，模糊后接近零。
# 只取菜单内部，排除圆角、卡片边框和滚动区边缘。菜单自身的文字会干扰部分像素，保留原帧供复核。
Add-Type -AssemblyName System.Drawing
if (!('FolderMenuEdges' -as [type])) {
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
public static class FolderMenuEdges {
    public static double[] Sample(byte[] before, byte[] open, byte[] closed, int width, int left, int top, int right, int bottom) {
        var ratios=new List<double>();
        var restored=new List<double>();
        for(int y=top;y<bottom-1;y++) for(int x=left;x<right-1;x++) {
            int a=(y*width+x)*4;
            for(int step=4;step<=width*4;step*=width) {
                int k=a;
                for(int c=a+1;c<a+3;c++)
                    if(Math.Abs(before[c+step]-before[c])>Math.Abs(before[k+step]-before[k])) k=c;
                double d=before[k+step]-before[k];
                if(Math.Abs(d)<40) continue;
                ratios.Add((open[k+step]-open[k])/d);
                restored.Add((closed[k+step]-closed[k])/d);
            }
        }
        ratios.Sort(); restored.Sort();
        int n=ratios.Count;
        return new double[]{n,n==0?double.NaN:ratios[n/2],n==0?double.NaN:restored[n/2]};
    }
}
'@
}
$cases=@(Import-Csv -LiteralPath "$dest/panel.cases.csv" -Encoding UTF8)
Write-Output $environment
$rows=foreach ($c in $cases) {
    $w=[int]$c.pxWidth; $h=[int]$c.pxHeight
    if ($w -lt 2 -or $h -lt 2) { throw 'Invalid frame size' }
    $sx=$w/[double]$c.dipWidth; $sy=$h/[double]$c.dipHeight
    $frames=@{}
    foreach ($state in 'before','open','closed') {
        $path=Join-Path $dest "panel.$($c.case)-$state"
        $bytes=[IO.File]::ReadAllBytes("$path.bgra")
        if ($bytes.Length -ne $w*$h*4) { throw 'Invalid frame length' }
        $frames[$state]=$bytes
        $bitmap=[Drawing.Bitmap]::new($w,$h,[Drawing.Imaging.PixelFormat]::Format32bppRgb)
        try {
            $bits=$bitmap.LockBits([Drawing.Rectangle]::new(0,0,$w,$h),'WriteOnly',$bitmap.PixelFormat)
            try { [Runtime.InteropServices.Marshal]::Copy($bytes,0,$bits.Scan0,$bytes.Length) } finally { $bitmap.UnlockBits($bits) }
            $bitmap.Save("$path.png",[Drawing.Imaging.ImageFormat]::Png)
            if ($state -eq 'open') {
                $g=[Drawing.Graphics]::FromImage($bitmap)
                try {
                    if ([double]$c.cardW -gt 0) {
                        $g.DrawRectangle([Drawing.Pens]::Cyan,[float]($sx*$c.cardX),[float]($sy*$c.cardY),[float]($sx*$c.cardW),[float]($sy*$c.cardH))
                    }
                    $g.DrawRectangle([Drawing.Pens]::Orange,[float]($sx*$c.menuX),[float]($sy*$c.menuY),[float]($sx*$c.menuW),[float]($sy*$c.menuH))
                } finally { $g.Dispose() }
                $bitmap.Save("$path-bounds.png",[Drawing.Imaging.ImageFormat]::Png)
            }
        } finally { $bitmap.Dispose() }
    }
    $x=[double]$c.menuX; $y=[double]$c.menuY
    $right=$x+[double]$c.menuW; $bottom=$y+[double]$c.menuH
    $v=[double]$c.viewX; $t=[double]$c.viewY
    $zones=@{inside=@($v,$t,($v+[double]$c.viewW),($t+[double]$c.viewH))}
    if ([double]$c.cardW -gt 0) {
        $edge=[double]$c.cardX+[double]$c.cardW
        $base=[double]$c.cardY+[double]$c.cardH
        $zones.right=@($edge,[double]$c.cardY,$right,$base)
        $zones.below=@($x,$base,$right,([double]$c.dipHeight-34))
    }
    foreach ($label in ($zones.Keys | Sort-Object)) {
        $r=$zones[$label]
        $leftPx=[int][Math]::Ceiling($sx*[Math]::Max(($x+16),($r[0]+4)))
        $topPx=[int][Math]::Ceiling($sy*[Math]::Max(($y+16),($r[1]+4)))
        $endX=[int][Math]::Floor($sx*[Math]::Min(($right-16),($r[2]-4)))
        $endY=[int][Math]::Floor($sy*[Math]::Min(($bottom-16),($r[3]-4)))
        $endX=[Math]::Min($w,$endX); $endY=[Math]::Min($h,$endY)
        if ($endX -le $leftPx -or $endY -le $topPx) { continue }
        $result=[FolderMenuEdges]::Sample($frames.before,$frames.open,$frames.closed,$w,$leftPx,$topPx,$endX,$endY)
        $status=if ($result[0] -lt 50 -or [Math]::Abs($result[2]-1) -gt .05) { 'inconclusive' }
            elseif ([Math]::Abs($result[1]) -lt .08) { 'blur' } else { 'sharp' }
        [pscustomobject]@{case=$c.case;zone=$label;edges=$result[0];open=[Math]::Round($result[1],4);closed=[Math]::Round($result[2],4);status=$status}
    }
}
$rows | Export-Csv -LiteralPath "$dest/edges.csv" -NoTypeInformation -Encoding UTF8
$rows | Format-Table -AutoSize
# 超时后离线复核时留下已完成部分的读数，但不可将不完整的组记为通过。
if ($cases.Count -ne 8 -or (Test-Path -LiteralPath "$dest/panel.error")) { throw 'Incomplete menu cases' }
if ($RequireBlur) {
    if ($cases | Where-Object { $_.menuTint -ne '0.72' -or $_.effect -eq '0' -or $_.under -eq '0' -or $_.hidden -ne $_.under -or
        ([double]$_.cardW -gt 0 -and $_.cardTint -ne '0.72') }) { throw 'Incomplete menu frost' }
    if ($rows | Where-Object status -eq 'sharp') { throw 'Sharp edges under menu' }
    foreach ($c in $cases) {
        $needed=if ($c.case -like 'small-*') { 3 } else { 1 }
        $valid=@($rows | Where-Object { $_.case -eq $c.case -and $_.status -eq 'blur' -and ($needed -eq 3 -or $_.zone -eq 'inside') })
        if ($valid.Count -lt $needed) { throw "Insufficient samples: $($c.case)" }
    }
}
