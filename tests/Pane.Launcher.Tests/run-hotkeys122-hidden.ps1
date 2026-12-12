param([switch]$SwitchWindow)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path "$PSScriptRoot/../..").Path
. "$repo/scripts/remove-tree.ps1"
$out=New-Item -Type Directory (Join-Path ([IO.Path]::GetTempPath()) ("PaneWindow-"+[guid]::NewGuid().ToString('N')))
try {
$probe=Join-Path $out ('Window'+[guid]::NewGuid().ToString('N')+'.exe')
$guard=Get-Content -Raw -Encoding UTF8 "$repo/experiments/027-idle/HiddenDesktop.cs"
Add-Type -TypeDefinition ($guard + @'
public class Window122 {
 [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern uint SetErrorMode(uint mode);
 [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool ShowWindow(IntPtr window,int command);
 [STAThread] public static void Main(){
  SetErrorMode(0x8003);
  HiddenDesktop027.Require();
  string path=System.Reflection.Assembly.GetExecutingAssembly().Location;
  using(var form=new System.Windows.Forms.Form()){
   var timer=new System.Windows.Forms.Timer{Interval=100};
   var end=DateTime.UtcNow.AddSeconds(15);
   timer.Tick+=(s,e)=>{
    if(System.IO.File.Exists(path+".exit")||DateTime.UtcNow>end){form.Close();return;}
    if(!System.IO.File.Exists(path+".ready")){
     form.WindowState=System.Windows.Forms.FormWindowState.Minimized;
     ShowWindow(form.Handle,7);
     System.IO.File.WriteAllText(path+".tmp",form.Handle.ToInt64().ToString());
     System.IO.File.Move(path+".tmp",path+".ready");
    }
   };
   timer.Start();System.Windows.Forms.Application.Run(form);
  }
 }
}
'@) -ReferencedAssemblies System.Windows.Forms -OutputAssembly $probe -OutputType WindowsApplication
Add-Type -TypeDefinition $guard
$runner=(Resolve-Path "$PSScriptRoot/bin/Debug/net10.0-windows/Pane.Launcher.Tests.exe").Path
$mode=if($SwitchWindow){'--180-hidden'}else{'--122-hidden'}
$code=[HiddenDesktop027]::Run($runner,@($mode,$probe),$out.FullName,25000)
Get-Content -LiteralPath "$probe.log" -Encoding utf8
if($code){throw "隐藏桌面验收失败 $code"}
} finally {
    try{
        # Shell 启动的窗口探针可能晚于测试宿主退出；只等待本轮随机路径对应的进程。
        if($probe){
            foreach($child in [Diagnostics.Process]::GetProcessesByName([IO.Path]::GetFileNameWithoutExtension($probe))){
                try{
                    if(!$child.HasExited -and $child.MainModule.FileName -eq $probe -and !$child.WaitForExit(2000)){
                        Stop-PaneFixtureProcess $child
                    }
                }finally{$child.Dispose()}
            }
        }
    }finally{Remove-PaneTemporaryItem $out.FullName 'PaneWindow-'}
}
