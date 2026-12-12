# 删除文件或目录树：遇到链接（符号链接、目录联接）只删链接本身、不进入；只读属性先去掉；支持超长路径。
function Remove-LinkSafeTree([string]$Path){
    $long='\\?\'+[IO.Path]::GetFullPath($Path).TrimEnd('\')
    if([IO.Directory]::Exists($long)){$item=[IO.DirectoryInfo]::new($long)}elseif([IO.File]::Exists($long)){$item=[IO.FileInfo]::new($long)}else{return}
    $link=[IO.FileAttributes]::ReparsePoint
    if($item.Attributes -band $link){if($item -is [IO.DirectoryInfo]){[IO.Directory]::Delete($item.FullName,$false)}else{$item.Delete()};return}
    if($item -is [IO.FileInfo]){if($item.IsReadOnly){$item.IsReadOnly=$false};$item.Delete();return}
    $dirs=[Collections.Generic.List[IO.DirectoryInfo]]::new()
    $stack=[Collections.Generic.Stack[IO.DirectoryInfo]]::new();$stack.Push($item)
    while($stack.Count){
        $dir=$stack.Pop();$dirs.Add($dir)
        foreach($child in $dir.GetFileSystemInfos()){
            if($child.Attributes -band $link){if($child -is [IO.DirectoryInfo]){[IO.Directory]::Delete($child.FullName,$false)}else{$child.Delete()}}
            elseif($child -is [IO.DirectoryInfo]){$stack.Push($child)}
            else{if($child.IsReadOnly){$child.IsReadOnly=$false};$child.Delete()}
        }
    }
    for($i=$dirs.Count-1;$i -ge 0;$i--){$dirs[$i].Attributes=[IO.FileAttributes]::Directory;$dirs[$i].Delete()}
}

# 只回收本轮分配的直接子项。每次重试都重新验证根；树内链接由 Remove-LinkSafeTree 单独摘除。
function Remove-PaneTemporaryItem([string]$Path,[string]$Prefix){
    $full=[IO.Path]::GetFullPath($Path)
    $parent=[IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
    if([IO.Path]::GetDirectoryName($full) -ne $parent -or !$Prefix -or ![IO.Path]::GetFileName($full).StartsWith($Prefix,[StringComparison]::Ordinal)){
        throw "临时清理路径无效：$full"
    }
    for($attempt=0;;$attempt++){
        try{
            for($dir=[IO.DirectoryInfo]::new($parent);$null -ne $dir;$dir=$dir.Parent){
                if($dir.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "临时目录经过重解析点：$dir"}
            }
            try{$attributes=[IO.File]::GetAttributes($full)}
            catch [IO.FileNotFoundException]{return}
            catch [IO.DirectoryNotFoundException]{return}
            if($attributes -band [IO.FileAttributes]::ReparsePoint){throw "拒绝清理重解析点：$full"}
            Remove-LinkSafeTree $full
            try{$null=[IO.File]::GetAttributes($full)}
            catch [IO.FileNotFoundException]{return}
            catch [IO.DirectoryNotFoundException]{return}
            throw [IO.IOException]::new("临时项仍被占用：$full")
        }catch [IO.IOException],[UnauthorizedAccessException]{
            if($attempt -ge 12){throw}
            Start-Sleep -Milliseconds 200
        }
    }
}

# 父进程持有目录，隐藏桌面任务即使被超时终止也能在父进程的 finally 中清理。
function Invoke-PaneTemporaryScope([string]$Prefix,[scriptblock]$Run){
    $savedTemp=$env:TEMP
    $savedTmp=$env:TMP
    $path=Join-Path ([IO.Path]::GetTempPath()) ($Prefix+[IO.Path]::GetRandomFileName())
    $directory=New-Item -ItemType Directory -Path $path -ErrorAction Stop
    try{
        $env:TEMP=$directory.FullName
        $env:TMP=$directory.FullName
        & $Run
    }finally{
        $env:TEMP=$savedTemp
        $env:TMP=$savedTmp
        Remove-PaneTemporaryItem $directory.FullName $Prefix
    }
}

# 只接受夹具持有的进程对象。旧版 Windows PowerShell 的 Process.Kill 没有进程树参数。
function Stop-PaneFixtureProcess([Diagnostics.Process]$Process){
    if($Process.HasExited){return}
    & taskkill.exe @('/F','/T','/PID',[string]$Process.Id) | Out-Null
    if(!$Process.WaitForExit(5000)){throw "测试进程未退出：$($Process.Id)"}
}
