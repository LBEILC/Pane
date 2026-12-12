param([switch]$Check)
# 公开组件库（docs/components/，GitHub Pages 发布的静态站点）的同步与校验。
# 组件只有一份来源：维护者仓库的原型目录（prototype/）。本脚本把目录页和它用到的组件、令牌、图标原样复制过去，
# 只有「新功能还没进资源的草稿文案」（ui/strings.draft.js）换成空表，公开站点不出现未定稿的文字。
#   同步：powershell -ExecutionPolicy Bypass -File scripts/sync-public-components.ps1
#   校验：加 -Check，只比较不写入；有差异、多余文件或公开不宜的内容时非 0 退出。
# 公开仓库里没有原型目录，docs/components/ 本身就是组件库，直接改那里即可，本脚本什么也不做。
$ErrorActionPreference='Stop'
[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
$repo=Split-Path $PSScriptRoot -Parent
$source=Join-Path $repo 'prototype'
$target=Join-Path $repo 'public/docs/components'
if(!(Test-Path -LiteralPath (Join-Path $source 'components.html'))){
    Write-Host '没有原型目录：docs/components/ 就是组件库本体，无需同步'
    return
}

# 目标路径 → 来源路径（相对原型目录）；$null 表示由本脚本生成。
$map=[ordered]@{
    'index.html'='components.html'
    'tokens.css'='tokens.css'
    'style.css'='style.css'
    'components.css'='components.css'
    'page-scroll.js'='page-scroll.js'
    'icons/lucide.js'='icons/lucide.js'
    'icons/pane-app.svg'='icons/pane-app.svg'
    'icons/LUCIDE-LICENSE.txt'='icons/LUCIDE-LICENSE.txt'
    'wallpapers/dusk.svg'='wallpapers/dusk.svg'
}
foreach($file in (Get-ChildItem -LiteralPath (Join-Path $source 'ui') -File | Sort-Object Name)){
    if($file.Extension -notin '.js','.css'){continue}
    $map["ui/$($file.Name)"]="ui/$($file.Name)"
}
$draft="// 公开组件库不带未定稿的文案：组件只用 strings.g.js 里真实界面资源的文字。`r`nwindow.PANE_STRINGS_DRAFT = {};`r`n"
$map['ui/strings.draft.js']=$null

# 公开站点不应出现的内容：内部文档路径、内部任务编号、原型目录路径。禁用词表（docs/internal.md）存在时一并扫描。
$hygiene=@(
    [regex]::new('docs/(?!dev/|components/)','IgnoreCase'),
    [regex]::new('(?<![\w.-])site/','IgnoreCase'),
    [regex]::new('\bPANE-\d+'),
    [regex]::new('prototype/','IgnoreCase'),
    [regex]::new('\b(orca|codex)\b','IgnoreCase')
)
$policy=Join-Path $repo 'docs/internal.md'
if(Test-Path -LiteralPath $policy){
    . (Join-Path $PSScriptRoot 'forbidden-scan.ps1')
    $hygiene+=@(Read-ForbiddenRules $policy)
}

$utf8=[Text.UTF8Encoding]::new($false)
$problems=[Collections.Generic.List[string]]::new()
function Get-Expected([string]$Relative) {
    $from=$map[$Relative]
    if($null -eq $from){return $utf8.GetBytes($draft)}
    $path=Join-Path $source $from
    if(!(Test-Path -LiteralPath $path)){throw "原型缺少文件：$from"}
    return [IO.File]::ReadAllBytes($path)
}
# 文本按 LF 比较：同一份内容在不同换行设置下检出时不算漂移。
function Get-Normalized([byte[]]$Bytes,[string]$Relative) {
    if($Relative -match '\.(html|css|js|svg|txt)$'){return $utf8.GetString($Bytes).Replace("`r`n","`n")}
    return [Convert]::ToBase64String($Bytes)
}

# ui/index.js 里登记的每个组件都要有对应文件，目录页才不会 404。
$index=[IO.File]::ReadAllText((Join-Path $source 'ui/index.js'))
$list=[regex]::Match($index,'COMPONENTS\s*=\s*\[([^\]]*)\]')
if(!$list.Success){throw 'ui/index.js 缺少 COMPONENTS 列表'}
$cssOnly=[regex]::Match($index,'CSS_ONLY\s*=\s*new Set\(\[([^\]]*)\]')
$cssOnlyNames=@([regex]::Matches($cssOnly.Groups[1].Value,'"([^"]+)"') | ForEach-Object {$_.Groups[1].Value})
foreach($name in ([regex]::Matches($list.Groups[1].Value,'"([^"]+)"') | ForEach-Object {$_.Groups[1].Value})){
    if(!$map.Contains("ui/$name.css")){$problems.Add("组件缺少样式：ui/$name.css")}
    if($cssOnlyNames -notcontains $name -and !$map.Contains("ui/$name.js")){$problems.Add("组件缺少脚本：ui/$name.js")}
}

foreach($relative in $map.Keys){
    $expected=Get-Expected $relative
    $text=$utf8.GetString($expected)
    foreach($rule in $hygiene){if($rule.IsMatch($text)){$problems.Add("公开不宜（$rule）：$relative ← 原型 $($map[$relative])，请先改原型里的写法")}}
    $path=Join-Path $target $relative
    $same=(Test-Path -LiteralPath $path) -and ((Get-Normalized ([IO.File]::ReadAllBytes($path)) $relative) -eq (Get-Normalized $expected $relative))
    if($same){continue}
    if($Check){$problems.Add("与原型不一致：$relative");continue}
    New-Item -ItemType Directory -Force -Path (Split-Path $path -Parent) | Out-Null
    [IO.File]::WriteAllBytes($path,$expected)
    Write-Host "已更新：$relative"
}

# 公开目录里不在清单中的文件：同步时删除，校验时报出。
if(Test-Path -LiteralPath $target){
    $root=(Resolve-Path -LiteralPath $target).Path.TrimEnd('\')+'\'
    foreach($file in (Get-ChildItem -LiteralPath $target -File -Recurse)){
        $relative=$file.FullName.Substring($root.Length).Replace('\','/')
        if($map.Contains($relative)){continue}
        if($Check){$problems.Add("多余文件：$relative");continue}
        Remove-Item -LiteralPath $file.FullName -Force
        Write-Host "已删除：$relative"
    }
}

if($problems.Count){
    $problems | Write-Host
    throw "公开组件库校验失败：$($problems.Count) 项。先改原型，再运行 scripts/sync-public-components.ps1 同步"
}
Write-Host "公开组件库与原型一致：$($map.Count) 个文件"
