param([ValidateSet('jit','aot')][string]$Mode='jit',[ValidateSet('Window','Large','Entries')][string]$Part='Window',[switch]$HiddenChild,[string]$RunDirectory)
# JSON 工具（issue 135）：在隐藏桌面的演示实例里用 UI 自动化查窗口：格式化、报错、去转义、切换方式、长文本用时。
# 演示模式不读写真实剪贴板。
$ErrorActionPreference='Stop'
$repo=(Resolve-Path "$PSScriptRoot/../..").Path
Add-Type -Path "$repo/experiments/027-idle/HiddenDesktop.cs"
if (!$HiddenChild) {
    . "$repo/scripts/remove-tree.ps1"
    $scriptPath=$PSCommandPath
    Invoke-PaneTemporaryScope 'Pane-json-tool-' {
        $code=[HiddenDesktop027]::Run((Get-Command powershell.exe).Source,@('-NoProfile','-STA','-ExecutionPolicy','Bypass','-File',$scriptPath,'-Mode',$Mode,'-HiddenChild','-Part',$Part,'-RunDirectory',$env:TEMP),$repo,90000)
        $result=Join-Path $env:TEMP 'result.txt'
        if (Test-Path -LiteralPath $result) { Get-Content -LiteralPath $result -Encoding UTF8 }
        if ($code) { throw "JSON tool probe failed ($code)" }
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
$A=[Windows.Automation.AutomationElement]
function Find-Window([string]$title='JSON 工具') {
    $c=[Windows.Automation.AndCondition]::new([Windows.Automation.PropertyCondition]::new($A::ProcessIdProperty,$process.Id),[Windows.Automation.PropertyCondition]::new($A::NameProperty,$title))
    $end=[Environment]::TickCount+15000
    do { $w=$A::RootElement.FindFirst('Children',$c); if ($w) { return $w }; Start-Sleep -Milliseconds 80 } while ([Environment]::TickCount -lt $end)
    throw 'FAIL 窗口没有打开'
}
function Find-Named([string]$name,$type) {
    $window.FindFirst('Descendants',[Windows.Automation.AndCondition]::new([Windows.Automation.PropertyCondition]::new($A::ControlTypeProperty,$type),[Windows.Automation.PropertyCondition]::new($A::NameProperty,$name)))
}
function Read-Box([string]$name) {
    $e=Find-Named $name ([Windows.Automation.ControlType]::Edit)
    if (!$e -or $e.Current.IsOffscreen) { return $null }
    $e.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -replace "`r`n?","`n"
}
function Write-Box([string]$text) { (Find-Named '输入' ([Windows.Automation.ControlType]::Edit)).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($text) }
function Wait-That([scriptblock]$test,[string]$name,[int]$timeout=6000) {
    $end=[Environment]::TickCount+$timeout
    do { if (& $test) { Write-Line "PASS $name"; return }; Start-Sleep -Milliseconds 60 } while ([Environment]::TickCount -lt $end)
    $texts=@($window.FindAll('Descendants',[Windows.Automation.PropertyCondition]::new($A::ControlTypeProperty,[Windows.Automation.ControlType]::Text)) | Where-Object {!$_.Current.IsOffscreen} | ForEach-Object {$_.Current.Name} | Select-Object -First 30)
    throw "FAIL $name；窗口里的文字：$($texts -join ' | ')"
}
function Has-Text([string]$name) { $e=Find-Named $name ([Windows.Automation.ControlType]::Text); $e -and !$e.Current.IsOffscreen }
function Press([string]$name) { (Find-Named $name ([Windows.Automation.ControlType]::Button)).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
function Start-Sample([string]$sample) {
    $env:PANE_DESIGN_JSON=$sample
    $script:prefix=Join-Path $RunDirectory "panel-$sample"
    $data=New-Item -ItemType Directory (Join-Path $RunDirectory "data-$sample")
    [IO.File]::WriteAllText((Join-Path $data.FullName 'settings.json'),($settings | ConvertTo-Json -Depth 8))
    $script:process=Start-Pane $Mode $prefix $true $data.FullName
    Wait-Ready $process $prefix
    $script:window=Find-Window
}
try {
    $env:PANE_VERIFY='0'; $env:PANE_OBSERVE='1'; $env:PANE_MEMORY_STARTUP_LEVEL='0'; $env:PANE_DESIGN_OPEN='json'
    $env:PANE_BIN_DIR=Join-Path $repo 'src/Pane.App/bin'
    $modules=@{launcher=$true}
    foreach ($id in 'app-library','gestures','super-panel','clipboard','rename','ai','translation','folder-jump','power-timer','memo','words','screenshot') { $modules[$id]=$false }
    $glass=@{TintOpacity=.2; LuminosityOpacity=.2; Saturation=1; Highlight=.5; Shadow=.5; ExtraBlur=0}
    # 缺了必填项会被当成损坏的设置文件换回默认值
    $settings=@{Version=1; Modules=$modules; General=@{ShowTrayIcon=$false; Theme='Light'; AccentColor='#FF5874C9'; PanelRadius=20; MotionSpeed=1; GlassLight=$glass; GlassDark=$glass}; Launcher=@{Hotkey=@{Modifiers='Ctrl, Alt, Shift'; VirtualKey=134}}; Clipboard=@{Hotkey=@{Modifiers='Ctrl, Alt, Shift'; VirtualKey=135}}; Update=@{AutoUpdate=$false}}
    if ($Part -eq 'Entries') {
        $modules['json']=$true
        foreach ($case in @(
            @{Name='关键字直达'; Query='json {"a":1}'; Text='在 JSON 工具中打开'},
            @{Name='搜索命令'; Query='json'; Text='JSON 工具'},
            @{Name='像 JSON 的文字附件'; Query=''; Json='1'; Clipboard=$true; Text='格式化、校验、压缩，处理转义和 Unicode 编码'},
            @{Name='停用后没有命令'; Query='json'; Off=$true; Text='JSON 工具'},
            @{Name='能力页有卡片，默认可以打开'; Query=''; Open='settings'; Off=$true; Settings=$true; Text='在本机格式化、校验、压缩 JSON，处理转义和 Unicode 编码'})) {
            $modules['json']=!$case.Off; $modules['clipboard']=[bool]$case.Clipboard
            $env:PANE_DESIGN_OPEN=$(if($case.Settings){'settings'}else{''}); $env:PANE_DESIGN_SETTINGS=$(if($case.Settings){'modules'}else{''}); $env:PANE_DESIGN_QUERY=$case.Query; $env:PANE_DESIGN_JSON=$case.Json
            $id=[Guid]::NewGuid().ToString('N'); $prefix=Join-Path $RunDirectory $id
            $data=New-Item -ItemType Directory (Join-Path $RunDirectory "data-$id")
            [IO.File]::WriteAllText((Join-Path $data.FullName 'settings.json'),($settings | ConvertTo-Json -Depth 8))
            $process=Start-Pane $Mode $prefix $true $data.FullName
            Wait-Ready $process $prefix
            # 就绪后再呼出：启动时自动打开（PANE_DESIGN_OPEN=launcher）的时机太早，填入的查询可能不触发搜索
            if (!$case.Settings) { Send-Control $process $prefix 'show-launcher' 'shown-launcher' | Out-Null }
            $window=Find-Window $(if($case.Settings){'设置'}else{'启动器'})
            Assert-That (!(Get-ChildItem $data.FullName -Filter '*.bad-*')) "$($case.Name)：设置文件有效"
            if ($case.Off -and !$case.Settings) { Start-Sleep -Milliseconds 1500; Assert-That (!(Has-Text $case.Text)) $case.Name }
            elseif ($case.Settings) { Wait-That { [bool](Find-Named $case.Text ([Windows.Automation.ControlType]::Text)) } $case.Name }   # 卡片可能在滚动区外
            else { Wait-That { Has-Text $case.Text } $case.Name }
            Stop-Pane $process $prefix; $process=$null
        }
    } elseif ($Part -eq 'Window') {
        Start-Sample 'log'
        Wait-That { (Read-Box '结果') -like "{`n  `"code`": 0,`n  `"message`": `"请求成功`"*`"order_id`": 20261223000000017*128.50*`"extra`": {}*" } '打开就格式化，\u 还原成中文，数字写法不变'
        Assert-That (Has-Text 'JSON 格式正确') '状态写格式正确'
        Write-Box "{`"a`": 1`r`n `"delay`": 2}"
        Wait-That { Has-Text '此处之前缺少逗号' } '改坏后写原因'
        Assert-That ((Has-Text '第 2 行，第 2 列') -and (Read-Box '结果') -eq $null) '写行列，不留旧结果'
        Press '定位到出错处'
        $selected=(Find-Named '输入' ([Windows.Automation.ControlType]::Edit)).GetCurrentPattern([Windows.Automation.TextPattern]::Pattern).GetSelection()[0].GetText(-1)
        Assert-That ($selected -eq '"delay"') "定位选中出错的词（$selected）"
        Write-Box '"{\"a\":[1,2]}"'
        Wait-That { Has-Text '内容是转义过的 JSON' } '认出转义过的 JSON'
        Press '去转义并格式化'
        Wait-That { (Read-Box '结果') -eq "{`n  `"a`": [`n    1,`n    2`n  ]`n}" } '一步去转义并格式化'
        Assert-That ((Read-Box '输入') -eq '{"a":[1,2]}') '输入换成去转义后的文字'
        Press '用结果替换输入'
        Wait-That { (Read-Box '输入') -like "{`n  *" } '用结果替换输入'
        Press '清空输入'
        Wait-That { (Has-Text '处理结果显示在这里') -and !(Read-Box '输入') } '清空后回到空状态'
        Write-Box '[1]'
        Wait-That { (Read-Box '结果') -eq "[`n  1`n]" } '清空后可以接着用'
        Press '复制结果'
        Assert-That ([bool](Find-Window)) '复制后窗口不关'
        Press '关闭'
        $gone=[Environment]::TickCount+5000
        do { Start-Sleep -Milliseconds 80; $left=$A::RootElement.FindFirst('Children',[Windows.Automation.AndCondition]::new([Windows.Automation.PropertyCondition]::new($A::ProcessIdProperty,$process.Id),[Windows.Automation.PropertyCondition]::new($A::NameProperty,'JSON 工具'))) } while ($left -and [Environment]::TickCount -lt $gone)
        Assert-That (!$left) '关闭按钮关窗口'
    } else {
        Start-Sample 'uni'
        Wait-That { (Read-Box '结果') -eq '错误信息：数据库连接超时，请稍后重试' } '只带 \u 的普通文字直接转中文'
        Stop-Pane $process $prefix; $process=$null
        $clock=[Diagnostics.Stopwatch]::StartNew()
        Start-Sample 'big'
        Wait-That { Has-Text '结果较长，仅显示前 200,000 字符，复制时为完整内容' } '约 1 MB 的内容能处理完' 15000
        Assert-That ((Read-Box '结果').Length -eq 200000) '结果栏只放前一段'
        Write-Line "INFO big ready ms=$($clock.ElapsedMilliseconds) workingSetMB=$([int]((Get-Process -Id $process.Id).WorkingSet64/1MB))"
        Assert-That (!(Find-Named '用结果替换输入' ([Windows.Automation.ControlType]::Button)).Current.IsEnabled) '结果太长时不能替换输入'
    }
} catch { Write-Line "$_"; $code=1 }
finally { try { if ($process) { Stop-Pane $process $prefix } } catch { Write-Line "$_"; $code=1 } }
exit $code
