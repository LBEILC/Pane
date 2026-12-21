param([int]$Rounds=3,[switch]$HiddenChild)
# PANE-102：真实 Pane.App（Debug 构建，开发口径）经 pane.exe 冷拉起的冒烟与耗时。
# 只在独立的隐藏桌面里跑；临时数据目录和实例名；除 agent 外的能力全部停用（不监听剪贴板、不装钩子、不注册热键）；每轮测完 --exit。
# 先运行 run.ps1 发布入口，并构建 src/Pane.App（Debug）。
$ErrorActionPreference='Stop'
$repo=Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$out=Join-Path $repo 'out/pane-102'
Add-Type -Path (Join-Path $repo 'experiments/027-idle/HiddenDesktop.cs')
if(!$HiddenChild){
    New-Item -ItemType Directory -Force $out | Out-Null
    Remove-Item -LiteralPath (Join-Path $out 'smoke.log') -ErrorAction SilentlyContinue
    $code=[HiddenDesktop027]::Run((Get-Command powershell.exe).Source,@('-NoProfile','-ExecutionPolicy','Bypass','-File',$PSCommandPath,'-Rounds',"$Rounds",'-HiddenChild'),$repo,600000)
    if(Test-Path -LiteralPath (Join-Path $out 'smoke.log')){Get-Content -Encoding UTF8 -LiteralPath (Join-Path $out 'smoke.log')}
    if($code -ne 0){throw "真实 Pane 冒烟失败：$code"}
    return
}
[HiddenDesktop027]::Require()
$log=Join-Path $out 'smoke.log'
function Write-Log([string]$text){[IO.File]::AppendAllText($log,$text+"`n",[Text.UTF8Encoding]::new($false))}
$appDir=Join-Path $repo 'src/Pane.App/bin/Debug/net10.0-windows10.0.26100.0/win-x64'
$app=Join-Path $appDir 'Pane.App.exe'
if(!(Test-Path -LiteralPath $app)){throw "缺少 Debug 构建：$app"}
# 入口放在 <程序目录>\bin\ 下：按 ..\Pane.App.exe 找到主程序，和主程序同为开发口径。
$entryDir=Join-Path $appDir 'bin'
New-Item -ItemType Directory -Force $entryDir | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'bin/entry/pane.exe') -Destination (Join-Path $entryDir 'pane.exe') -Force
$entry=Join-Path $entryDir 'pane.exe'
foreach($item in @(Get-ChildItem Env:)){if($item.Name -match '^PANE_'){[Environment]::SetEnvironmentVariable($item.Name,$null)}}
foreach($name in 'HTTP_PROXY','HTTPS_PROXY','ALL_PROXY','http_proxy','https_proxy','all_proxy'){[Environment]::SetEnvironmentVariable($name,$null)}
$env:NO_PROXY='localhost,127.0.0.1,::1'
$env:PANE_DEV_HOTKEYS=''

function Invoke-Entry([string[]]$arguments){
    $start=[Diagnostics.ProcessStartInfo]::new($entry)
    $start.UseShellExecute=$false;$start.RedirectStandardOutput=$true;$start.RedirectStandardError=$true;$start.CreateNoWindow=$true
    $start.StandardOutputEncoding=[Text.UTF8Encoding]::new($false);$start.StandardErrorEncoding=[Text.UTF8Encoding]::new($false)
    # Windows PowerShell 跑在 .NET Framework 上，没有 ArgumentList；这里的参数都是固定的单词，不含空格和引号。
    $start.Arguments=[string]::Join(' ',$arguments)
    $watch=[Diagnostics.Stopwatch]::StartNew()
    $p=[Diagnostics.Process]::Start($start)
    $o=$p.StandardOutput.ReadToEndAsync();$e=$p.StandardError.ReadToEndAsync()
    if(!$p.WaitForExit(40000)){$p.Kill();throw "入口超时：$arguments"}
    $p.WaitForExit()
    $ms=$watch.Elapsed.TotalMilliseconds
    [pscustomobject]@{Exit=$p.ExitCode;Out=$o.Result;Err=$e.Result;Ms=$ms}
}
function Stop-Pane{
    $p=Start-Process -FilePath $app -ArgumentList @('--exit') -WindowStyle Hidden -PassThru
    if(!$p.WaitForExit(15000)){$p.Kill();throw '退出请求超时'}
    $deadline=[DateTime]::UtcNow.AddSeconds(10)
    while([DateTime]::UtcNow -lt $deadline){
        $left=@(Get-Process -Name 'Pane.App' -ErrorAction SilentlyContinue | Where-Object { try{$_.Path -eq $app}catch{$false} })
        if($left.Count -eq 0){return}
        Start-Sleep -Milliseconds 100
    }
    # 兜底只结束本轮这个路径下的测试实例，不碰别处的 Pane。
    Get-Process -Name 'Pane.App' -ErrorAction SilentlyContinue | Where-Object { try{$_.Path -eq $app}catch{$false} } | Stop-Process -Force
    throw '测试实例没有按时退出'
}

$cold=@();$warm=@()
try{
    foreach($round in 1..$Rounds){
        $data=Join-Path ([IO.Path]::GetTempPath()) ('Pane-102-smoke-'+[Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Force $data | Out-Null
        $env:PANE_DATA_DIR=$data;$env:PANE_INSTANCE='pane-102-smoke-'+[Guid]::NewGuid().ToString('N')
        $modules=[ordered]@{}
        foreach($id in 'launcher','app-library','clipboard','gestures','super-panel','ai','translation','folder-jump','rename','power-timer','screenshot','words','memo','cloud'){$modules[$id]=$false}
        $modules['agent']=$true
        $glass=@{TintOpacity=.2;LuminosityOpacity=.2;Saturation=1;Highlight=.5;Shadow=.5;ExtraBlur=0}
        $settings=@{Version=1;Modules=$modules;General=@{StartWithWindows=$false;ShowTrayIcon=$false;Theme='Light';AccentColor='#FF5874C9';PanelRadius=20;MotionSpeed=1;GlassLight=$glass;GlassDark=$glass};Launcher=@{Hotkey=@{Modifiers='Ctrl, Alt, Shift';VirtualKey=134}};Clipboard=@{Hotkey=@{Modifiers='Ctrl, Alt, Shift';VirtualKey=135}};Update=@{AutoUpdate=$false}}
        [IO.File]::WriteAllText((Join-Path $data 'settings.json'),($settings|ConvertTo-Json -Depth 8))
        try{
            $first=Invoke-Entry @('--version')
            if($first.Exit -ne 0){throw "冷拉起失败：exit=$($first.Exit) out=$($first.Out) err=$($first.Err)"}
            $cold+=$first.Ms
            $caps=Invoke-Entry @('capabilities')
            if(@(Get-ChildItem -LiteralPath $data -Filter 'settings.json.bad-*').Count -gt 0){throw '测试设置没被接受（回退成了默认设置）'}
            $capsJson=$caps.Out|ConvertFrom-Json
            if(!$capsJson.result.enabled){throw "内部开关没生效：$($caps.Out)"}
            $guide=Invoke-Entry @('guide')
            if($guide.Exit -ne 0 -or !$guide.Out.StartsWith('# pane')){throw "guide 失败：$($guide.Out)$($guide.Err)"}
            $clip=Invoke-Entry @('clip','list')
            $clipCode=($clip.Out|ConvertFrom-Json).error.code
            # PANE-104 起 clip 命令已接通：这里剪贴板能力停用，报 module_disabled。
            if($clip.Exit -ne 4 -or $clipCode -ne 'module_disabled'){throw "剪贴板停用时 clip list 应为 module_disabled：$($clip.Out)"}
            # PANE-106：能力启用时密钥库已加载、secret 命令已接通；剪贴板能力停用时 --from-clip 报 module_disabled，不建任何密钥。
            $secrets=Invoke-Entry @('secret','list')
            if($secrets.Exit -ne 0 -or @(($secrets.Out|ConvertFrom-Json).result.secrets).Count -ne 0){throw "secret list 失败：$($secrets.Out)$($secrets.Err)"}
            $add=Invoke-Entry @('secret','add','SMOKE_KEY','--from-clip','0123456789abcdef0123456789abcdef')
            if($add.Exit -ne 4 -or ($add.Out|ConvertFrom-Json).error.code -ne 'module_disabled'){throw "剪贴板停用时 secret add 应为 module_disabled：$($add.Out)"}
            # PANE-107：get / run 已接通。名字不存在时 get 的标准输出为空、错误 JSON 在标准错误、退出码 3；run 在子进程启动前出错时退出码 125。
            $get=Invoke-Entry @('secret','get','SMOKE_KEY')
            if($get.Exit -ne 3 -or $get.Out.Length -ne 0 -or ($get.Err|ConvertFrom-Json).error.code -ne 'secret_not_found'){throw "secret get 应为 secret_not_found：$($get.Exit) $($get.Out)$($get.Err)"}
            $run=Invoke-Entry @('secret','run','--from-clip','0123456789abcdef0123456789abcdef','--as','SMOKE','--','cmd','/c','exit','0')
            if($run.Exit -ne 125 -or $run.Out.Length -ne 0 -or ($run.Err|ConvertFrom-Json).error.code -ne 'module_disabled'){throw "剪贴板停用时 secret run --as 应为 125 module_disabled：$($run.Exit) $($run.Out)$($run.Err)"}
            foreach($i in 1..20){$r=Invoke-Entry @('--version');if($r.Exit -ne 0){throw '热调用失败'};$warm+=$r.Ms}
            Write-Log ("round=$round cold-version={0:F0}ms pane={1} caps.enabled={2} guide.chars={3} clip.list={4} secret.list=ok secret.add.clipboardOff=module_disabled secret.get=secret_not_found secret.run.clipboardOff=125" -f $first.Ms,($first.Out|ConvertFrom-Json).result.pane,$capsJson.result.enabled,$guide.Out.Length,$clipCode)
        }
        finally{Stop-Pane}
        Remove-Item -LiteralPath $data -Recurse -Force -ErrorAction SilentlyContinue
    }
    $c=@($cold|Sort-Object);$w=@($warm|Sort-Object)
    Write-Log ("MEASURE real-pane(Debug JIT, core) cold --version n={0} min={1:F0}ms median={2:F0}ms max={3:F0}ms" -f $c.Count,$c[0],$c[[Math]::Floor($c.Count/2)],$c[-1])
    Write-Log ("MEASURE real-pane warm --version n={0} median={1:F1}ms p95={2:F1}ms" -f $w.Count,$w[[Math]::Floor($w.Count/2)],$w[[Math]::Min($w.Count-1,[int][Math]::Ceiling($w.Count*.95)-1)])
}
catch{Write-Log ("ERROR "+$_.ToString());throw}
finally{Remove-Item -LiteralPath (Join-Path $entryDir 'pane.exe') -ErrorAction SilentlyContinue}
