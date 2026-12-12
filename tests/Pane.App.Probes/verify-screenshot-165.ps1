param([Parameter(Mandatory=$true)][string]$Executable,[switch]$Memory,[switch]$PinDrag,
    [Alias('165','-165')][switch]$Engine,[Alias('166','-166')][switch]$HostCases,
    [Alias('171','-171')][switch]$Commands,[Alias('173','-173')][switch]$Hotkeys,
    [Alias('174','-174')][switch]$Phase2,[Alias('175','-175')][switch]$Pins,[Alias('176','-176')][switch]$LongShot,[Alias('177','-177')][switch]$Record,
    [Alias('182','-182')][switch]$LongShotBrowser,[Alias('185','-185')][switch]$FourWay,[Alias('181','-181')][switch]$RecordAudio,
    [Alias('194','-194')][switch]$DelayArea,[ValidateSet('Down','Right')][string]$Measure185,
    [switch]$RecordGlass,[switch]$RecordWgc,[switch]$RecordPerformance,[switch]$RecordOffscreen,[switch]$VisibleFixture,[switch]$Inside)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path "$PSScriptRoot/../..").Path
if($Commands){
    # 启动器命令在独立的搜索测试项目中验证，沿用假索引和执行器。
    & dotnet.exe @('run','--project',"$repo/tests/Pane.Launcher.Tests",'-c','Release','--','--171')
    exit $LASTEXITCODE
}
Add-Type -Path "$repo/experiments/027-idle/HiddenDesktop.cs"
if($VisibleFixture -and !($Pins -or $RecordGlass)){throw '可见夹具仅用于实时贴图和玻璃面板录制'}
if($RecordOffscreen -and !($RecordWgc -or $RecordPerformance)){throw '屏幕外窗口仅用于窗口录制探针'}
if(!$Inside -and !$VisibleFixture -and !$RecordOffscreen -and !$LongShotBrowser) {
    $binary=(Resolve-Path -LiteralPath $Executable).Path
    $arguments=@('-NoProfile','-ExecutionPolicy','Bypass','-File',$PSCommandPath,'-Executable',$binary,'-Inside')
    if($Memory){$arguments+='-Memory'}
    if($PinDrag){$arguments+='-PinDrag'}
    if($Pins){$arguments+='-Pins'}
    if($Record){$arguments+='-Record'}
    if($RecordAudio){$arguments+='-RecordAudio'}
    if($RecordWgc){$arguments+='-RecordWgc'}
    if($RecordGlass){$arguments+='-RecordGlass'}
    if($RecordPerformance){$arguments+='-RecordPerformance'}
    if($Phase2){$arguments+='-Phase2'}
    if($LongShot){$arguments+='-LongShot'}
    if($FourWay){$arguments+='-FourWay'}
    if($Engine){$arguments+='-Engine'}
    if($HostCases){$arguments+='-HostCases'}
    if($Hotkeys){$arguments+='-Hotkeys'}
    if($DelayArea){$arguments+='-DelayArea'}
    $shell=(Get-Command powershell.exe).Source
    $result=[HiddenDesktop027]::Run($shell,$arguments,$repo,180000)
    if($result -or !$FourWay){exit $result}
    # 各方向使用新进程，工作集峰值不会继承上一组 PNG 解码与条带缓存。
    . "$repo/scripts/remove-tree.ps1"
    foreach($direction in @('Down','Right')){
        $result=Invoke-PaneTemporaryScope 'Pane-LongShot-' {
            [HiddenDesktop027]::Run($shell,($arguments+@('-Measure185',$direction)),$repo,180000)
        }
        if($result){exit $result}
    }
    exit 0
}
if($VisibleFixture){$env:PANE_VERIFY_LIVE_PIXELS='1'}elseif(!$RecordOffscreen -and !$LongShotBrowser){[HiddenDesktop027]::Require()}
. "$repo/src/Pane.App/scripts/common.ps1"
$out=New-Item -ItemType Directory -Force "$repo/.codex-runs/165"
$prefix=Join-Path $out.FullName ([Guid]::NewGuid().ToString('N'))
$env:PANE_RESULT=$prefix
$env:PANE_INSTANCE=$prefix
$env:PANE_DATA_DIR=if($Measure185){Join-Path ([IO.Path]::GetTempPath()) ('Pane-185-'+[Guid]::NewGuid().ToString('N'))}else{"$prefix-data"}
$env:PANE_DEMO='1'
$env:PANE_VERIFY='1'
$env:PANE_VERIFY_SCREENSHOT_SUITE=if($Engine){'165'}elseif($HostCases){'166'}elseif($Hotkeys){'173'}elseif($DelayArea){'194'}else{$null}
if($LongShotBrowser){
    & powershell.exe @('-NoProfile','-ExecutionPolicy','Bypass','-File',"$repo/tests/Pane.Native.Tests/build-182.ps1")
    if($LASTEXITCODE){throw '长截图原生帧读取用例失败'}
    # 复用应用发布时已经还原的 WebView2 SDK；夹具使用独立的浏览器数据目录。
    $assets=Get-Content -Raw "$repo/src/Pane.App/obj/project.assets.json" | ConvertFrom-Json
    $package=$assets.libraries.psobject.Properties | Where-Object Name -like 'Microsoft.Web.WebView2/*' | Select-Object -First 1
    $sdk=$assets.packageFolders.psobject.Properties.Name | ForEach-Object {Join-Path $_ $package.Value.path} | Where-Object {Test-Path $_} | Select-Object -First 1
    $core=Join-Path $sdk 'lib/net462/Microsoft.Web.WebView2.Core.dll'
    [void][Reflection.Assembly]::LoadFrom($core)
    Add-Type -Path "$PSScriptRoot/LongShotBrowserSource.cs" -ReferencedAssemblies System.Drawing,System.Windows.Forms,$core
    $env:PANE_VERIFY_BROWSER_WINDOW=[LongShotBrowserSource]::Start("$prefix-web",(Join-Path $sdk 'runtimes/win-x64/native')).ToInt64().ToString()
    $env:PANE_VERIFY_BROWSER_RENDERER=[LongShotBrowserSource]::Renderer
}
if($Measure185){
    [HiddenDesktop027]::Require()
    $env:PANE_VERIFY_SCREENSHOT_SUITE="185-$Measure185"
}elseif($LongShot -or $FourWay){
    [HiddenDesktop027]::Require()
    Add-Type -Path "$PSScriptRoot/LongShotSource.cs" -ReferencedAssemblies System.Drawing,System.Windows.Forms
    if($FourWay){[LongShotSource]::DrawFooterFixture("$prefix-footer-")}
    $env:PANE_VERIFY_LONG_WINDOW=[LongShotSource]::Start("$prefix-page.png").ToInt64().ToString()
    if($FourWay){$env:PANE_VERIFY_SCREENSHOT_SUITE='185'}
}
if($Record -or $RecordWgc -or $RecordPerformance){
    if($RecordOffscreen){$env:PANE_RECORD_OFFSCREEN='1'}else{[HiddenDesktop027]::Require()}
    $env:PANE_VERIFY_SCREENSHOT_SUITE=if($RecordPerformance){'177-perf'}elseif($RecordWgc){'177-wgc'}else{'177'}
    if($RecordPerformance){
        Add-Type -Path "$PSScriptRoot/RecordTimerSource.cs" -ReferencedAssemblies System.Drawing,System.Windows.Forms
        $env:PANE_RECORD_TIMER=[RecordTimerSource]::Start([bool]$RecordOffscreen).ToInt64().ToString()
    }
}
if($Pins){
    Add-Type -Path "$PSScriptRoot/LivePinSource.cs" -ReferencedAssemblies System.Drawing,System.Windows.Forms
    $env:PANE_VERIFY_LIVE_SOURCE=[LivePinSource]::Start().ToInt64().ToString()
}
if($RecordGlass){
    $env:PANE_VERIFY_SCREENSHOT_SUITE='glass-record'
    Add-Type -Path "$PSScriptRoot/RecordTimerSource.cs" -ReferencedAssemblies System.Drawing,System.Windows.Forms
    $env:PANE_RECORD_TIMER=[RecordTimerSource]::Start($true).ToInt64().ToString()
}
if($PinDrag){$env:PANE_VERIFY_PIN_MOVE='1'}
if($Phase2){
    Add-Type -AssemblyName System.Drawing
    $sample=[Drawing.Bitmap]::new(1920,1080)
    $graphics=[Drawing.Graphics]::FromImage($sample)
    $font=[Drawing.Font]::new('Microsoft YaHei UI',32,[Drawing.GraphicsUnit]::Pixel)
    try {
        $graphics.Clear([Drawing.Color]::White)
        $graphics.DrawString('截图测试',$font,[Drawing.Brushes]::Black,40,30)
        $graphics.DrawString('Hello Pane',$font,[Drawing.Brushes]::Black,40,90)
        $sample.Save("$prefix-ocr.png",[Drawing.Imaging.ImageFormat]::Png)
    } finally { $font.Dispose(); $graphics.Dispose(); $sample.Dispose() }
    $env:PANE_VERIFY_SCREENSHOT_174="$prefix-ocr.png"
}
if($Memory){$env:PANE_DEMO='0';$env:PANE_OBSERVE='1';$env:PANE_DEV_HOTKEYS='launcher=Ctrl+Alt+Shift+L;clipboard=Ctrl+Alt+Shift+C'}
if($RecordAudio){
    [HiddenDesktop027]::Require()
    $env:PANE_VERIFY_SCREENSHOT_SUITE='181'
    $audioFolder=Join-Path $env:PANE_DATA_DIR 'audio181'
}
$process=$null
try {
    $process=Start-Process -FilePath $Executable -PassThru -WindowStyle Hidden
    Wait-Ready $process $prefix
    if($Memory) {
        Start-Sleep -Seconds 10
        $process.Refresh()
        "observe=1 $Executable workingMiB=$($process.WorkingSet64/1MB) privateMiB=$($process.PrivateMemorySize64/1MB)" |
            Out-File -Append -Encoding utf8 "$out/idle.txt"
        Stop-Pane $process $prefix
    } else {
        [IO.File]::WriteAllText("$prefix.screenshot-test",'')
        $timeout=if($RecordPerformance -or $FourWay){140000}elseif($Record){90000}else{40000}
        if(!$process.WaitForExit($timeout)){throw '截图验证超时'}
        if($process.ExitCode){throw "截图验证退出码 $($process.ExitCode)"}
        if($RecordGlass -and !(Select-String -LiteralPath "$prefix.screenshot-result" -Pattern '^PASS glass-record$' -Quiet)){throw '玻璃面板录制验证失败'}
        if($RecordAudio){
            if(!(Select-String -LiteralPath "$prefix.screenshot-result" -Pattern '^PASS screenshot-181$' -Quiet)){throw '音频录制验证失败'}
            & powershell.exe @('-NoProfile','-ExecutionPolicy','Bypass','-File',"$repo/tests/Pane.Native.Tests/build-181.ps1",$audioFolder) *> "$prefix.audio-result"
            if($LASTEXITCODE){throw '音频解码验证失败'}
        }
        if($Phase2 -and !(Select-String -LiteralPath "$prefix.screenshot-result" -Pattern '^PASS screenshot-174$' -Quiet)){throw '截图二期验证失败'}
        if($DelayArea -and !(Select-String -LiteralPath "$prefix.screenshot-result" -Pattern '^PASS screenshot-194$' -Quiet)){throw '选区延时截图验证失败'}
        if($Pins -and !(Select-String -LiteralPath "$prefix.screenshot-result" -Pattern '^PASS screenshot-175$' -Quiet)){throw '贴图进阶验证失败'}
        if($LongShot -and !(Select-String -LiteralPath "$prefix.screenshot-result" -Pattern '^PASS screenshot-176$' -Quiet)){throw '长截图验证失败'}
        if($FourWay -and !(Select-String -LiteralPath "$prefix.screenshot-result" -Pattern '^PASS screenshot-185$' -Quiet)){throw '四向长截图验证失败'}
        if($LongShotBrowser -and !(Select-String -LiteralPath "$prefix.screenshot-result" -Pattern '^PASS screenshot-182$' -Quiet)){throw '浏览器长截图验证失败'}
        if($PinDrag -and !(Select-String -LiteralPath "$prefix.screenshot-result" -Pattern '^PASS pin-drag$' -Quiet)){throw "贴图拖动验证断言失败"}
    }
} finally {
    if($LongShotBrowser){[LongShotBrowserSource]::Stop()}
    if($RecordPerformance -or $RecordGlass){[RecordTimerSource]::Stop()}
    if($process){
        if(!$process.HasExited){Stop-Pane $process $prefix}
        $process.Dispose()
    }
    if($Measure185){
        . "$repo/scripts/remove-tree.ps1"
        Remove-PaneTemporaryItem $env:PANE_DATA_DIR 'Pane-185-'
    }
    if($RecordAudio -and (Test-Path -LiteralPath $audioFolder)){
        Get-ChildItem -LiteralPath $audioFolder -File | ForEach-Object {Remove-Item -LiteralPath $_.FullName -Force}
    }
}
