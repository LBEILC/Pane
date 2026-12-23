param([ValidateSet('jit','aot')][string]$Mode='jit',[switch]$HiddenChild,[string]$RunDirectory)
# 应用库底部快捷入口（PANE-116）：在隐藏桌面的演示实例里用 UI 自动化点入口，查二次确认、自动还原和收起。
# 每次 Invoke 约要 2 秒才返回，连点两下的间隔到不了 500 ms 以内，双击保护由原型检查和手测覆盖。
# 演示模式不执行电源命令，也不打开资源管理器。
$ErrorActionPreference='Stop'
$repo=(Resolve-Path "$PSScriptRoot/../..").Path
Add-Type -Path "$repo/experiments/027-idle/HiddenDesktop.cs"
if (!$HiddenChild) {
    . "$repo/scripts/remove-tree.ps1"
    $scriptPath=$PSCommandPath
    Invoke-PaneTemporaryScope 'Pane-library-quick-' {
        $code=[HiddenDesktop027]::Run((Get-Command powershell.exe).Source,@('-NoProfile','-STA','-ExecutionPolicy','Bypass','-File',$scriptPath,'-Mode',$Mode,'-HiddenChild','-RunDirectory',$env:TEMP),$repo,90000)
        $result=Join-Path $env:TEMP 'result.txt'
        if (Test-Path -LiteralPath $result) { Get-Content -LiteralPath $result -Encoding UTF8 }
        if ($code) { throw "Library quick probe failed ($code)" }
    }
    return
}
[HiddenDesktop027]::Require()
. "$repo/src/Pane.App/scripts/common.ps1"
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$report=Join-Path $RunDirectory 'result.txt'
$prefix=Join-Path $RunDirectory 'panel'
$process=$null
$code=0
function Write-Line([string]$text) { [IO.File]::AppendAllText($report,"$text`r`n",[Text.UTF8Encoding]::new($false)) }
function Assert-That([bool]$ok,[string]$name) { if (!$ok) { throw "FAIL $name" }; Write-Line "PASS $name" }
function Find-Button([string]$name) {
    $a=[Windows.Automation.AutomationElement]
    $condition=[Windows.Automation.AndCondition]::new(
        [Windows.Automation.PropertyCondition]::new($a::ProcessIdProperty,$process.Id),
        [Windows.Automation.PropertyCondition]::new($a::ControlTypeProperty,[Windows.Automation.ControlType]::Button),
        [Windows.Automation.PropertyCondition]::new($a::NameProperty,$name))
    foreach ($w in $a::RootElement.FindAll('Children',[Windows.Automation.PropertyCondition]::new($a::ProcessIdProperty,$process.Id))) {
        $found=$w.FindFirst('Descendants',$condition)
        if ($found -and !$found.Current.IsOffscreen) { return $found }
    }
}
function Wait-Button([string]$name,[bool]$present=$true,[int]$timeout=5000) {
    $end=[Environment]::TickCount+$timeout
    do { if ([bool](Find-Button $name) -eq $present) { return $true }; Start-Sleep -Milliseconds 40 } while ([Environment]::TickCount -lt $end)
    $false
}
function Press($button) { $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
try {
    $env:PANE_VERIFY='0'; $env:PANE_OBSERVE='1'; $env:PANE_MEMORY_STARTUP_LEVEL='0'; $env:PANE_DESIGN_APPLIBRARY=''
    $env:PANE_BIN_DIR=Join-Path $repo 'src/Pane.App/bin'
    $data=New-Item -ItemType Directory (Join-Path $RunDirectory 'data')
    $modules=@{launcher=$true; 'app-library'=$true}
    foreach ($id in 'gestures','super-panel','clipboard','rename','ai','translation','folder-jump','power-timer','memo','words','screenshot') { $modules[$id]=$false }
    $settings=@{Version=1; Modules=$modules; General=@{ShowTrayIcon=$false; Theme='Light'}; Update=@{AutoUpdate=$false}}
    [IO.File]::WriteAllText((Join-Path $data.FullName 'settings.json'),($settings | ConvertTo-Json -Depth 6))
    $process=Start-Pane $Mode $prefix $true $data.FullName
    Wait-Ready $process $prefix
    Send-Control $process $prefix 'show-app-library' 'shown-app-library' | Out-Null
    foreach ($name in '账号','设置','资源管理器','睡眠','重启','关机') { Assert-That (Wait-Button $name) "底栏有「$name」" }

    $button=Find-Button '关机'
    Press $button
    Assert-That (Wait-Button '再点一次关机') '点一下变成「再点一次关机」'
    Assert-That (Wait-Button '关机') '约 3 秒后还原'
    Assert-That (Wait-Button '账号') '没点第二下不收起'

    Press (Find-Button '重启')
    Press (Find-Button '睡眠')
    Assert-That ((Wait-Button '再点一次睡眠') -and (Wait-Button '重启')) '改点另一项，前一项还原'
    Press (Find-Button '再点一次睡眠')
    Assert-That (Wait-Button '资源管理器' $false) '再点一次后应用库收起'

    Send-Control $process $prefix 'show-app-library' 'shown-app-library' | Out-Null
    Assert-That (Wait-Button '睡眠') '重新打开后没有残留的确认'
    Press (Find-Button '资源管理器')
    Assert-That (Wait-Button '资源管理器' $false) '点资源管理器后收起'
    foreach ($name in '设置','账号') {
        Send-Control $process $prefix 'show-app-library' 'shown-app-library' | Out-Null
        [void](Wait-Button $name)
        Press (Find-Button $name)
        Assert-That (Wait-Button '资源管理器' $false) "点「$name」后应用库收起"
        $title=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'设置')
        $own=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$process.Id)
        $end=[Environment]::TickCount+5000; $window=$null
        do { $window=[Windows.Automation.AutomationElement]::RootElement.FindFirst('Children',[Windows.Automation.AndCondition]::new($title,$own)); Start-Sleep -Milliseconds 60 } while (!$window -and [Environment]::TickCount -lt $end)
        Assert-That ([bool]$window) "点「$name」后设置窗口打开"
    }
} catch { Write-Line "$_"; $code=1 }
finally { try { Stop-Pane $process $prefix } catch { Write-Line "$_"; $code=1 } }
exit $code
