# Windows PowerShell x64。默认测本树，ViewRevision 只替换同项目的两个视图文件。
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9_-]+$')][string]$Label,
    [ValidatePattern('^[a-fA-F0-9]{7,40}$')][string]$ViewRevision,
    [ValidateRange(1,3)][int]$Runs=3,
    [switch]$Child
)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path "$PSScriptRoot/../..").Path
$group=Join-Path $repo "out/pane74/jump-$Label"
$binary=Join-Path $group 'build'
$exe=Join-Path $binary 'aot/Pane.App.exe'
$fixture=Join-Path $repo 'experiments/library-perf'
Add-Type -Path "$repo/experiments/027-idle/HiddenDesktop.cs"
if (!$Child) {
    if (![Environment]::Is64BitProcess) { throw '需要 64 位 PowerShell' }
    $null=New-Item -ItemType Directory -Path $group
    # 只在诊断副本的 OnShown 挂载探针，发布后立即恢复进程环境。
    $previous=$env:CustomAfterMicrosoftCommonTargets
    $encoding=[Console]::OutputEncoding
    try {
        [Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
        foreach ($name in 'AppLibraryView.xaml.cs','AppLibraryView.Drag.cs') {
            $relative="src/Pane.App/Views/$name"
            if ($ViewRevision) {
                $source=(& git @('-C',$repo,'show',($ViewRevision+':'+$relative))) -join [Environment]::NewLine
                if ($LASTEXITCODE) { throw "无法读取 $relative" }
            } else { $source=[IO.File]::ReadAllText("$repo/$relative") }
            if ($name -eq 'AppLibraryView.xaml.cs') {
                $hook='DesignPreview();'
                if ([regex]::Matches($source,[regex]::Escape($hook)).Count -ne 1) { throw '检查 OnShown 诊断点' }
                $source=$source.Replace($hook,$hook+' if (Environment.GetEnvironmentVariable("PANE_LIBRARY_CHECK")=="jump" && Environment.GetEnvironmentVariable("PANE_VERIFY")=="1") _=MeasureJump();')
            }
            [IO.File]::WriteAllText("$group/$name",$source)
        }
        Copy-Item -LiteralPath "$PSScriptRoot/AppLibraryJumpProbe.cs" -Destination $group
        $env:CustomAfterMicrosoftCommonTargets="$group/jump.targets"
        $targets=@'
<Project>
  <ItemGroup Condition="'$(MSBuildProjectName)'=='Pane.App'">
    <Compile Remove="Views\AppLibraryView.xaml.cs;Views\AppLibraryView.Drag.cs" />
    <Compile Include="$(MSBuildThisFileDirectory)AppLibraryView.xaml.cs" Link="Views\AppLibraryView.xaml.cs" />
    <Compile Include="$(MSBuildThisFileDirectory)AppLibraryView.Drag.cs" Link="Views\AppLibraryView.Drag.cs" />
    <Compile Include="$(MSBuildThisFileDirectory)AppLibraryJumpProbe.cs" />
  </ItemGroup>
</Project>
'@
        [IO.File]::WriteAllText($env:CustomAfterMicrosoftCommonTargets,$targets)
        & "$repo/src/Pane.App/scripts/build.ps1" -Mode aot -Cached -OutputRoot $binary *> "$group/build.log"
    } finally {
        $env:CustomAfterMicrosoftCommonTargets=$previous
        [Console]::OutputEncoding=$encoding
    }
    Copy-Item -LiteralPath "$repo/src/Pane.App/Pane.App.csproj" -Destination $binary
    [pscustomobject]@{Version=(Get-Item $exe).VersionInfo.ProductVersion;ViewRevision=$ViewRevision
        SHA256=(Get-FileHash $exe).Hash;Runs=$Runs;Started=(Get-Date -Format o)} |
        Export-Csv "$group/build.csv" -NoTypeInformation -Encoding UTF8
    $arguments=@('-NoProfile','-ExecutionPolicy','Bypass','-File',$PSCommandPath,'-Child','-Label',$Label,'-Runs',$Runs)
    $code=[HiddenDesktop027]::Run((Join-Path $PSHOME 'powershell.exe'),$arguments,$repo,($Runs*180000))
    if ($code) { throw "隐藏桌面退出码 $code，检查 $group 下的 error.txt 与回执" }

    # 每个请求单列耗时。未观察到的事件留空，不能计入中位数。
    $rows=foreach ($run in 1..$Runs) {
        foreach ($round in 1..6) {
            $samples=@(Import-Csv "$group/run$run/control.j$round.csv")
            $count=if ($round%2) { 1 } else { 50 }
            if ($samples.Count -ne $count) { throw '记录数不符' }
            foreach ($s in $samples) {
                $scale=1000.0/[double]$s.Frequency
                [pscustomobject]@{
                    Run=$run;Round=$round;Seq=$s.Seq;Index=$s.Index;Target=$s.Target
                    QueueMs=([long]$s.Start-[long]$s.Request)*$scale
                    UiMs=([long]$s.Return-[long]$s.Start)*$scale
                    FrameMs=$(if ([long]$s.Frame) { ([long]$s.Frame-[long]$s.Request)*$scale })
                    ContentMs=$(if ([long]$s.Content) { ([long]$s.Content-[long]$s.Request)*$scale })
                    ReadbackMs=$(if ([long]$s.Content) { ([long]$s.Content-[long]$s.Submit)*$scale })
                    Empty=$s.Empty;NoPix=$s.NoPix;FirstMatches=$s.FirstMatches;Expected=$s.Expected
                }
            }
        }
    }
    $rows | Export-Csv "$group/timing.csv" -NoTypeInformation -Encoding UTF8
    $missing=@(Get-ChildItem "$group/run*/control.j*.done" | Where-Object { [IO.File]::ReadAllText($_.FullName) -ne 'ok' })
    if ($missing.Count) { throw "$($missing.Count) 轮存在目标缺帧、首张不匹配或内容缺失，请检查原始记录" }
    Write-Output "完成 $($rows.Count) 个请求，见 $group/timing.csv"
    return
}

[HiddenDesktop027]::Require()
try {
    Add-Type -Path "$fixture/LibraryProbe.cs"
    [LibraryProbe]::SuppressDialogs()
    Add-Type -AssemblyName System.Drawing
    . "$fixture/fixture.ps1"
    if (!(Test-Path "$binary/Pane.App.csproj" -PathType Leaf)) { throw '缺少开发实例标志' }
    Get-ChildItem Env: | Where-Object Name -Like 'PANE_*' | ForEach-Object {
        [Environment]::SetEnvironmentVariable($_.Name,$null)
    }
    $env:PANE_VERIFY='1'
    $env:PANE_OBSERVE='1'
    $env:PANE_LIBRARY_CHECK='jump'
    $env:PANE_DEV_HOTKEYS='launcher=Ctrl+Alt+Shift+J;clipboard=Ctrl+Alt+Shift+K;app-library=Ctrl+Alt+Shift+L'
    for ($run=1;$run -le $Runs;$run++) {
        $dir=Join-Path $group "run$run"
        New-Item -ItemType Directory -Path $dir | Out-Null
        $data=Join-Path $dir 'data'
        $prefix=Join-Path $dir 'control'
        New-LibraryFixture $data 223
        $env:PANE_INSTANCE=[guid]::NewGuid().ToString('N')
        $env:PANE_DATA_DIR=$data
        $env:PANE_RESULT=$prefix
        $p=$null
        try {
            $start=[Diagnostics.ProcessStartInfo]::new($exe,'--autostart')
            $start.UseShellExecute=$false
            $start.CreateNoWindow=$true
            $p=[Diagnostics.Process]::Start($start)
            [IO.File]::WriteAllText("$dir/pid.txt",$p.Id)
            $clock=[Diagnostics.Stopwatch]::StartNew()
            while (![IO.File]::Exists("$prefix.ready")) {
                if ($p.HasExited -or $clock.Elapsed.TotalSeconds -gt 35) { throw '等待就绪失败' }
                [Threading.Thread]::Sleep(50)
            }
            [Threading.Thread]::Sleep(100)
            $ready=[IO.File]::ReadAllText("$prefix.ready")
            if (!$ready.StartsWith("pid=$($p.Id);") -or $ready -notmatch "demo=0;.*tray=0;theme=Light" -or
                $ready -notmatch 'module.app-library=Running' -or $ready -notmatch 'clipboard=True' -or [IO.File]::Exists("$prefix.settings-recovered")) { throw '测试实例或夹具不符' }
            # 只读探针等待启动时的后台任务结束，确认已发布的缓存规模及未启动真实扫描。
            [IO.File]::WriteAllText("$prefix.launcher-index",'1')
            $clock.Restart()
            while (![IO.File]::Exists("$prefix.launcher-process-result")) {
                if ($p.HasExited -or $clock.Elapsed.TotalSeconds -gt 10) { throw '索引探针超时' }
                [Threading.Thread]::Sleep(50)
            }
            [Threading.Thread]::Sleep(100)
            $index=[IO.File]::ReadAllText("$prefix.launcher-index-result")
            $worker=[IO.File]::ReadAllText("$prefix.launcher-process-result")
            if (!$index.StartsWith("total=223;") -or !$index.Contains(";icons=223;") -or
                !$worker.Contains(";cachedApps=223;") -or !$worker.Contains(';childPid=0;')) { throw '索引来源或规模不符' }
            $probe=[LibraryProbe]::new($p,$prefix)
            for($round=1;$round -le 6;$round++){
                $probe.Open()
                if ($probe.Dpi -ne 96) { throw '需使用 100% 缩放' }
                $clock.Restart()
                while (![IO.File]::Exists("$prefix.j$round.done")) {
                    if ($p.HasExited -or $clock.Elapsed.TotalSeconds -gt 15) { throw '等待检查超时' }
                    [Threading.Thread]::Sleep(100)
                }
                $null=$probe.Close()
                $state=[IO.File]::ReadAllText("$prefix.j$round.done")
                if ($state -notin 'ok','missing') { throw $state }
                [Threading.Thread]::Sleep(500)
            }
        } finally {
            if ($p -and !$p.HasExited) {
                try {
                    [IO.File]::WriteAllText("$prefix.exit",'1')
                    if (!$p.WaitForExit(10000)) { throw '正常退出超时' }
                } finally { if (!$p.HasExited) { $p.Kill(); $null=$p.WaitForExit(5000) } }
            }
        }
        if ($p.ExitCode -ne 0 -or [IO.File]::ReadAllText("$prefix.stopped") -ne 'hotkeys=0;tray=0;panels=0' -or
            [IO.File]::ReadAllText("$prefix.clipboard-stopped") -notmatch 'registered=False;removed=True' -or
            [IO.File]::ReadAllText("$prefix.gesture-stopped") -notmatch 'unhook=1') { throw '清理回执不完整' }
        $p.Dispose()
    }
} catch {
    [IO.File]::WriteAllText("$group/error.txt","$($_.Exception.Message) line $($_.InvocationInfo.ScriptLineNumber)")
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
