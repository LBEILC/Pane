param([ValidateSet('Both','jit','aot')][string]$Mode='Both',[switch]$Cached,[string]$OutputRoot,[string]$VersionOverride)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
if(!$OutputRoot){$OutputRoot=Join-Path $root 'bin'}
. (Join-Path $root '../../scripts/release-version.ps1')
# pane.exe 每种输出都要 NativeAOT 发布，链接时要在 PATH 里找到 vswhere.exe；只改本进程的环境变量，不改系统 PATH。
. (Join-Path $root '../../scripts/find-build-tools.ps1')
$env:PATH=(Split-Path (Find-PaneVsWhere) -Parent)+';'+$env:PATH
$hash=& git @('-C',$root,'rev-parse','--short','HEAD')
if($LASTEXITCODE -ne 0){throw '无法读取提交哈希'}
$count=& git @('-C',$root,'rev-list','--count',$hash)
if($LASTEXITCODE -ne 0){throw '无法读取提交数'}
$version=Get-PaneReleaseVersion (Join-Path $root 'ReleaseNotes') $VersionOverride
$modes=if($Mode-eq 'Both'){@('jit','aot')}else{@($Mode)}
# 命令行入口 pane.exe（任务 200 3.5）：始终 NativeAOT，放进每种输出的 bin\ 下，连同 skill\SKILL.md。
# 开发目录里 <输出>\bin\pane.exe 按 ..\Pane.App.exe 找到主程序；打包时随 payload 进安装包和便携版。
$cli=Join-Path $OutputRoot 'cli'
$cliArguments=@('publish',"$root/../Pane.Cli/Pane.Cli.csproj",'-c','Release','-r','win-x64',"-p:Version=$version","-p:FileVersion=$version.$count","-p:InformationalVersion=$version+$hash",'-p:IncludeSourceRevisionInInformationalVersion=false','-o',$cli)
if($Cached){$cliArguments+=@('--source',"$env:USERPROFILE/.nuget/packages",'-p:NuGetAudit=false')}
& (Get-Command dotnet.exe -ErrorAction Stop).Source $cliArguments
if($LASTEXITCODE-ne 0){throw '命令行入口构建失败'}
foreach($kind in $modes){
    $aot=if($kind-eq 'aot'){'true'}else{'false'}
    $arguments=@('publish',"$root/Pane.App.csproj",'-c','Release','-r','win-x64',"-p:PublishAot=$aot","-p:Version=$version","-p:InformationalVersion=$version+$hash","-p:IncludeSourceRevisionInInformationalVersion=false",'-o',"$OutputRoot/$kind")
    $arguments+="-p:FileVersion=$version.$count"
    if($Cached){$arguments+=@('--source',"$env:USERPROFILE/.nuget/packages",'-p:NuGetAudit=false')}
    & (Get-Command dotnet.exe -ErrorAction Stop).Source $arguments
    if($LASTEXITCODE-ne 0){throw "$kind 构建失败"}
    $bin=Join-Path "$OutputRoot/$kind" 'bin'
    New-Item -ItemType Directory -Path (Join-Path $bin 'skill') -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $cli 'pane.exe') -Destination (Join-Path $bin 'pane.exe') -Force
    Copy-Item -LiteralPath (Join-Path $cli 'skill/SKILL.md') -Destination (Join-Path $bin 'skill/SKILL.md') -Force
}
