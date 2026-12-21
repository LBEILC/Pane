param([switch]$UpdateSnapshots,[switch]$SkipEntry)
# PANE-102：发布 pane.exe（NativeAOT），再运行契约快照、管道和拉起测试。
# 测试实例用随机 PANE_INSTANCE；PANE_APP_EXE 只指向测试程序自己或不存在的文件，不会拉起、也不连接正在用的 Pane。
$ErrorActionPreference='Stop'
$repo=Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
# 回环管道之外不走网络，但仍照规矩去掉代理变量。
foreach($name in 'HTTP_PROXY','HTTPS_PROXY','ALL_PROXY','http_proxy','https_proxy','all_proxy'){Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue}
$env:NO_PROXY='localhost,127.0.0.1,::1'
# NativeAOT 链接要在 PATH 里找到 vswhere.exe（只改本进程的环境变量）。
. (Join-Path $repo 'scripts/find-build-tools.ps1')
$env:PATH=(Split-Path (Find-PaneVsWhere) -Parent)+';'+$env:PATH
$entryDir=Join-Path $PSScriptRoot 'bin/entry'
$arguments=@()
if(!$SkipEntry){
    & dotnet @('publish',(Join-Path $repo 'src/Pane.Cli/Pane.Cli.csproj'),'-c','Release','-r','win-x64','-o',$entryDir,'-p:NuGetAudit=false')
    if($LASTEXITCODE -ne 0){throw '命令行入口发布失败'}
    $entry=Join-Path $entryDir 'pane.exe'
    Write-Host ("MEASURE entry size={0:N0} bytes" -f (Get-Item -LiteralPath $entry).Length)
    $arguments+=@('--entry',$entry)
}
& dotnet @('build',(Join-Path $PSScriptRoot 'Pane.Agent.Tests.csproj'),'-c','Release','-p:NuGetAudit=false')
if($LASTEXITCODE -ne 0){throw 'Agent 测试构建失败'}
if($UpdateSnapshots){$arguments+='--update-snapshots'}
& (Join-Path $PSScriptRoot 'bin/Release/net10.0-windows/Pane.Agent.Tests.exe') @arguments
if($LASTEXITCODE -ne 0){throw "Agent 测试失败：$LASTEXITCODE"}
