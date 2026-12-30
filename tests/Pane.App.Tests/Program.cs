using Pane.Services;
using Pane.Contracts;
using Pane.Settings;
using Pane.Hosting;
using System.Text.Json;
static class Program
{
 static int checks;
 static void Check(bool condition,string name){checks++;if(!condition)throw new Exception(name);}
 static async Task Main(string[] args){
  using var temporary = TestTemp.EnvironmentScope.Enter("Pane-App-");
  if(args is ["--arke"]){try{ArkeTests.Run(measureRecent:true);}catch(Exception e){Console.Error.WriteLine(e);Environment.ExitCode=1;}return;}
  if(args is ["--ai-cloud-live"]){try{await AiCloudLiveTests.Run();}catch(Exception e){Console.Error.WriteLine(e);Environment.ExitCode=1;}return;}
  if(args is ["--longshot"]){try{var clock=System.Diagnostics.Stopwatch.StartNew();int n153=LongShot153Tests.Run();var first=clock.Elapsed;int n155=LongShot155Tests.Run();Console.WriteLine($"PASS longshot 153={n153} ({first.TotalSeconds:F1}s) 155={n155} ({(clock.Elapsed-first).TotalSeconds:F1}s)");}catch(Exception e){Console.Error.WriteLine(e);Environment.ExitCode=1;}return;}
  if(args is ["--148"]){await Selection148();return;}
  if(args is ["--desktop-shell-probe",var probe]){SetupLaunchTests.Probe(probe);return;}
  if(args.Length==4 && args[0]=="--uninstall-child-fixture"){File.WriteAllText(args[1],JsonSerializer.Serialize(args.Skip(2).ToArray()));Environment.ExitCode=7;return;}
  if(args.Length is 3 or 4 && args[0]=="--verify-release") { await ReleaseVerification.Run(args[1],args[2],args.Length==4 && args[3]=="--fake-server");return; }
  if(args is ["--fonts"]){try{await FontTests.Run();}catch(Exception e){Console.Error.WriteLine(e);Environment.ExitCode=1;}return;}
  if(args is ["--updates"]){try{int total=await UpdateTests.Run();total+=await MirrorUpdateTests.Run();Console.WriteLine($"PASS update suites assertions={total}");}catch(Exception e){Console.Error.WriteLine(e);Environment.ExitCode=1;}return;}
  if(args is ["--update-e2e-before",var beforeOld,var beforeNew,var beforeEvidence]){await UpdateEndToEnd.Run(beforeOld,beforeNew,beforeEvidence,true);return;}
  if(args is ["--update-e2e",var oldPackage,var newPackage,var evidence]){await UpdateEndToEnd.Run(oldPackage,newPackage,evidence);return;}
  if(args is ["--157"] or ["--setup-only"] or ["--single-instance-only"] or ["--portable-only"]){
   var fixture=new PaneSettings(1,new(false,true,ThemeMode.Dark,"#FF5874C9",20,1,new(.2,.2,1,1,1,0),new(.2,.2,1,1,1,0)),new(new(KeyModifiers.Alt,32)),new(new(KeyModifiers.Ctrl,86)));
   if(args[0]=="--157"){try{await SetupTests.Registration157(fixture);}catch(Exception e){Console.Error.WriteLine(e);Environment.ExitCode=1;}return;}
   if(args[0]=="--portable-only"){await PortableTests.Run(fixture);return;}
   if(args[0]=="--single-instance-only"){SingleInstanceTests.Run();Autostart099Tests.Run(fixture);return;}
   try {int total=SetupLaunchTests.Run();total+=await SetupTests.Run(fixture);total+=UninstallTests.Run();total+=await UpdateTests.Run();total+=await MirrorUpdateTests.Run();total+=await SetupFailureTests.Run(fixture);total+=await SetupLinkTests.Run(fixture);total+=await AgentSetupTests.Run(fixture);
   Console.WriteLine($"PASS setup suites assertions={total}");}catch(Exception error){Console.WriteLine(error);Environment.ExitCode=1;}return;
  }
  checks+=FontTests.CheckFallback();
  foreach(var failure in new[]{SelectionFailure.None,SelectionFailure.Empty,SelectionFailure.Unsupported,SelectionFailure.Elevated,SelectionFailure.Timeout}){
   var fake=new Fake{Failure=failure};var reader=new SelectionReader(fake,()=>false);var result=await reader.ReadAsync(default);Check(result.Failure==failure&&result.Program==Fake.Exe,"direct result and source program "+failure);Check(fake.Calls.SequenceEqual(["direct"]),"no clipboard");
  }
  {
   var fake=new Fake();var result=await new SelectionReader(fake,()=>true).ReadAsync(default);Check(result.Text=="selected"&&result.Failure==SelectionFailure.None,"fallback text");Check(fake.Calls.SequenceEqual(["direct","snapshot","copy","read","restore"]),"snapshot copy restore order");Check(fake.Data=="original-all-formats","restore snapshot");
  }
  {var fake=new Fake{Changes=false};var result=await new SelectionReader(fake,()=>true).ReadAsync(default);Check(result.Failure==SelectionFailure.Timeout,"copy timeout");Check(fake.Data=="original-all-formats"&&fake.Calls.Last()=="restore","restore on timeout");}
  {var fake=new Fake{Failure=SelectionFailure.Elevated};var result=await new SelectionReader(fake,()=>true).ReadAsync(default);Check(result.Failure==SelectionFailure.Elevated&&fake.Calls.Count==1,"elevated no clipboard");}
  {var fake=new Fake{SnapshotFails=true};var result=await new SelectionReader(fake,()=>true).ReadAsync(default);Check(result.Failure==SelectionFailure.ClipboardUnavailable&&!fake.Calls.Contains("copy"),"snapshot failure no copy");}
  {var fake=new Fake{DirectDelay=700};var watch=System.Diagnostics.Stopwatch.StartNew();var result=await new SelectionReader(fake,()=>true).ReadAsync(default);Check(result.Failure==SelectionFailure.Timeout&&watch.ElapsedMilliseconds<680,"600ms overall deadline");await Task.Delay(150);Check(fake.Calls.Count==1,"late UIA cannot copy");}
  {var fake=new Fake{Changes=false};using var cancel=new CancellationTokenSource(40);try{await new SelectionReader(fake,()=>true).ReadAsync(cancel.Token);throw new Exception("cancellation missing");}catch(OperationCanceledException){checks++;}await Task.Delay(30);Check(fake.Data=="original-all-formats","cancel restores");}
  ClipboardHistorySuppression.IgnoreNext(2);Check(ClipboardHistorySuppression.TryConsume()&&ClipboardHistorySuppression.TryConsume()&&!ClipboardHistorySuppression.TryConsume(),"ignore next N");
  ClipboardHistorySuppression.IgnoreSequence(42);ClipboardHistorySuppression.CancelPending();Check(ClipboardHistorySuppression.TryConsume(42)&&!ClipboardHistorySuppression.TryConsume(43),"delayed notification sequence");
  var hotkey=new Hotkey(KeyModifiers.Alt,32);
  checks+=DoubleTapBindingsTests.Run();
  checks+=BuiltInNamesTests.Run();
  checks+=Screenshot111Tests.Run();
  checks+=LongShot153Tests.Run();
  checks+=LongShot155Tests.Run();
  checks+=Launcher115Tests.Run();
  checks+=await Crash077Tests.Run();
  var settings=new PaneSettings(1,new(false,true,ThemeMode.Dark,"#FF5874C9",20,1,new(.2,.2,1,1,1,0),new(.2,.2,1,1,1,0)),new(hotkey),new(new(KeyModifiers.Ctrl,86)));
  checks+=RestrictedHotkeyTests.Run(settings, !args.Contains("--no-global-hotkeys"));
  checks+=ClipboardWidth124Tests.Run(settings);
  checks+=SearchEngine147Tests.Run(settings);
  {
   var oldScreenshot=JsonSerializer.Deserialize("{}",SettingsJson.Default.ScreenshotSettings)!;
   Check(!settings.Screenshot.LongShotTrim&&!oldScreenshot.LongShotTrim,"长截图新设置与旧文件缺少裁剪字段时默认保留完整选区");
   var optedIn=JsonSerializer.Deserialize("{\"LongShotTrim\":true}",SettingsJson.Default.ScreenshotSettings)!;
   Check(optedIn.LongShotTrim,"长截图保留已保存的裁剪选择");
  }
  string json=JsonSerializer.Serialize(settings,SettingsJson.Default.PaneSettings);using var document=JsonDocument.Parse(json);var old=string.Join(",",document.RootElement.EnumerateObject().Where(p=>p.Name!="SuperPanel").Select(p=>"\""+p.Name+"\":"+p.Value.GetRawText()));
  var loaded=JsonSerializer.Deserialize("{"+old+"}",SettingsJson.Default.PaneSettings)!;Check(loaded.SuperPanel.TriggerButton==SuperPanelButton.X1&&loaded.SuperPanel.HoldMilliseconds==400&&loaded.SuperPanel.ClipboardFallback,"old settings defaults");
  var dir=Path.Combine(AppContext.BaseDirectory,"results","settings");var store=new SettingsStore(dir,settings);store.Save(settings with{SuperPanel=new(true,SuperPanelButton.Middle,650,false,false){DisabledPrograms=["test.exe"]}});store.Load();Check(store.Current.SuperPanel.HoldMilliseconds==650&&store.Current.SuperPanel.TriggerButton==SuperPanelButton.Middle,"super settings roundtrip");
  await AiCloudTests.Run(settings);
  checks+=WinVHotkey084Tests.Run(settings);
  checks+=SuperPanel184Tests.Run(settings);
  var legacyWords=System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();legacyWords.Remove("Words");legacyWords.Remove("Modules");
  var wordsDefaults=JsonSerializer.Deserialize(legacyWords.ToJsonString(),SettingsJson.Default.PaneSettings)!;
  Check(wordsDefaults.Words==new WordsSettings()&&wordsDefaults.Modules==null,"093 old settings defaults");
  {// PANE-35：旧设置文件没有 Pane 云 AI 的三项，读出来仍是「自定义接口」、模型为 null；新值能存回读出
   var legacyAi=System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();var aiNode=legacyAi["Ai"]!.AsObject();aiNode.Remove("UseCloud");aiNode.Remove("CloudModel");aiNode.Remove("CloudTranslationModel");
   var aiDefaults=JsonSerializer.Deserialize(legacyAi.ToJsonString(),SettingsJson.Default.PaneSettings)!;
   Check(!aiDefaults.Ai.UseCloud&&aiDefaults.Ai.CloudModel==null&&aiDefaults.Ai.CloudTranslationModel==null&&aiDefaults.Ai.Provider==settings.Ai.Provider&&aiDefaults.Ai.Actions.Length==settings.Ai.Actions.Length,"PANE-35 old ai settings defaults");
   var cloudAi=JsonSerializer.Deserialize(JsonSerializer.Serialize(settings with{Ai=settings.Ai with{UseCloud=true,CloudModel="anthropic/claude-haiku-5-5"}},SettingsJson.Default.PaneSettings),SettingsJson.Default.PaneSettings)!;
   Check(cloudAi.Ai.UseCloud&&cloudAi.Ai.CloudModel=="anthropic/claude-haiku-5-5"&&cloudAi.Ai.CloudTranslationModel==null,"PANE-35 cloud ai roundtrip");}
  {// 186：旧设置文件的 SyncOptions 没有三选一后端的字段，读出来仍是 Pane 云、默认记住主口令，原有开关不丢；新字段能存回读出
   var legacySync=System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(settings with{SyncOptions=new(Enabled:true,Clipboard:true,Notes:false)},SettingsJson.Default.PaneSettings))!.AsObject();var syncNode=legacySync["SyncOptions"]!.AsObject();
   foreach(var key in new[]{"Backend","FolderPath","DavUrl","DavUser","LibraryId","DavAllowWeakEtag","RememberKey"})syncNode.Remove(key);
   var syncDefaults=JsonSerializer.Deserialize(legacySync.ToJsonString(),SettingsJson.Default.PaneSettings)!.SyncOptions;
   Check(syncDefaults.Enabled&&syncDefaults.Clipboard&&!syncDefaults.Notes&&syncDefaults.Backend==SyncBackendKind.Cloud&&syncDefaults.FolderPath==null&&syncDefaults.DavUrl==null&&syncDefaults.DavUser==null&&syncDefaults.LibraryId==null&&!syncDefaults.DavAllowWeakEtag&&syncDefaults.RememberKey,"186 old sync options defaults");
   var freeSync=JsonSerializer.Deserialize(JsonSerializer.Serialize(settings with{SyncOptions=new(Enabled:true,Backend:SyncBackendKind.WebDav,DavUrl:"https://dav.example.com/dav/Pane/",DavUser:"name@example.com",LibraryId:"7f3c9a2e",DavAllowWeakEtag:true,RememberKey:false)},SettingsJson.Default.PaneSettings),SettingsJson.Default.PaneSettings)!.SyncOptions;
   Check(freeSync.Backend==SyncBackendKind.WebDav&&freeSync.DavUrl=="https://dav.example.com/dav/Pane/"&&freeSync.DavUser=="name@example.com"&&freeSync.LibraryId=="7f3c9a2e"&&freeSync.DavAllowWeakEtag&&!freeSync.RememberKey,"186 free sync options roundtrip");}
  {// 187：旧设置文件没有剪贴板文件的几项，读出来是「允许中转、不自动写进系统剪贴板、缓存 2 GB / 14 天」，原有开关不丢；新值能存回读出；缓存上限是本机专属
   var legacy=System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(settings with{SyncOptions=new(Enabled:true,Clipboard:true,ClipScope:ClipSyncScope.Text)},SettingsJson.Default.PaneSettings))!.AsObject();
   legacy["SyncOptions"]!.AsObject().Remove("FileRelay");legacy["SyncOptions"]!.AsObject().Remove("LanAutoWrite");
   legacy["Clipboard"]!.AsObject().Remove("FileCacheMegabytes");legacy["Clipboard"]!.AsObject().Remove("FileCacheDays");
   var old187=JsonSerializer.Deserialize(legacy.ToJsonString(),SettingsJson.Default.PaneSettings)!;
   Check(old187.SyncOptions.Enabled&&old187.SyncOptions.Clipboard&&old187.SyncOptions.ClipScope==ClipSyncScope.Text&&old187.SyncOptions.FileRelay&&!old187.SyncOptions.LanAutoWrite&&old187.Clipboard.FileCacheMegabytes==2048&&old187.Clipboard.FileCacheDays==14,"187 old file transfer defaults");
   var new187=JsonSerializer.Deserialize(JsonSerializer.Serialize(settings with{SyncOptions=new(FileRelay:false,LanAutoWrite:true),Clipboard=settings.Clipboard with{FileCacheMegabytes=5120,FileCacheDays=30}},SettingsJson.Default.PaneSettings),SettingsJson.Default.PaneSettings)!;
   Check(!new187.SyncOptions.FileRelay&&new187.SyncOptions.LanAutoWrite&&new187.Clipboard.FileCacheMegabytes==5120&&new187.Clipboard.FileCacheDays==30,"187 file transfer options roundtrip");
   var exported=System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(new187,SettingsJson.Default.PaneSettings))!.AsObject();LocalSettingsFields.Apply(exported,null);
   Check(exported["Clipboard"]?["FileCacheMegabytes"] is null&&exported["Clipboard"]?["FileCacheDays"] is null&&exported["SyncOptions"] is null,"187 file cache is local only");}
  {// 190：旧设置文件没有 Screenshot.Ocr，读出来是「优先离线增强模型、默认位置」，截图原有设置不丢；新值能存回读出；整项是本机专属（不导出、导入保留本机的）
   var legacy=System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(settings with{Screenshot=settings.Screenshot with{DetectQr=false,LongShotTrim=false,Ocr=new(OcrEngineKind.System,@"D:\Models")}},SettingsJson.Default.PaneSettings))!.AsObject();
   legacy["Screenshot"]!.AsObject().Remove("Ocr");
   var old190=JsonSerializer.Deserialize(legacy.ToJsonString(),SettingsJson.Default.PaneSettings)!;
   Check(old190.Screenshot.Ocr is null&&old190.Screenshot.OcrOptions.Engine==OcrEngineKind.Offline&&old190.Screenshot.OcrOptions.ModelDirectory is null&&!old190.Screenshot.DetectQr&&!old190.Screenshot.LongShotTrim,"190 old ocr defaults");
   var partialJson=System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(settings with{Screenshot=settings.Screenshot with{Ocr=new(ModelDirectory:@"D:\Models")}},SettingsJson.Default.PaneSettings))!.AsObject();
   partialJson["Screenshot"]!["Ocr"]!.AsObject().Remove("Engine");
   var partial190=JsonSerializer.Deserialize(partialJson.ToJsonString(),SettingsJson.Default.PaneSettings)!;
   Check(partial190.Screenshot.OcrOptions.Engine==OcrEngineKind.Offline&&partial190.Screenshot.OcrOptions.ModelDirectory==@"D:\Models","190 ocr missing engine defaults");
   var new190=JsonSerializer.Deserialize(JsonSerializer.Serialize(settings with{Screenshot=settings.Screenshot with{Ocr=new(OcrEngineKind.System,@"D:\Models\Pane OCR")}},SettingsJson.Default.PaneSettings),SettingsJson.Default.PaneSettings)!;
   Check(new190.Screenshot.OcrOptions.Engine==OcrEngineKind.System&&new190.Screenshot.OcrOptions.ModelDirectory==@"D:\Models\Pane OCR","190 ocr options roundtrip");
   var exported=System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(new190,SettingsJson.Default.PaneSettings))!.AsObject();LocalSettingsFields.Apply(exported,null);
   Check(exported["Screenshot"]?["Ocr"] is null&&exported["Screenshot"]?["DetectQr"] is not null,"190 ocr options are local only");
   var incoming=System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(settings with{Screenshot=settings.Screenshot with{Ocr=new(OcrEngineKind.Offline,@"E:\Other")}},SettingsJson.Default.PaneSettings))!.AsObject();
   LocalSettingsFields.Apply(incoming,System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(new190,SettingsJson.Default.PaneSettings))!.AsObject());
   var imported=JsonSerializer.Deserialize(incoming.ToJsonString(),SettingsJson.Default.PaneSettings)!;
   Check(imported.Screenshot.OcrOptions.Engine==OcrEngineKind.System&&imported.Screenshot.OcrOptions.ModelDirectory==@"D:\Models\Pane OCR","190 import keeps local ocr options");}
  foreach (bool enabled in new[] { false, true })
  {
   var legacy = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
   legacy["Clipboard"]!["Dedupe"] = enabled;
   legacy["Clipboard"]!.AsObject().Remove("DedupeScope");
   var oldClip = legacy.Deserialize(SettingsJson.Default.PaneSettings)!.Clipboard;
   Check(oldClip.Dedupe == enabled && oldClip.DedupeScope == ClipDedupeScope.Consecutive, "192 旧设置保留开关和连续范围");
   foreach (var scope in Enum.GetValues<ClipDedupeScope>())
   {
    var current = settings with { Clipboard = oldClip with { DedupeScope = scope } };
    var exported = JsonSerializer.SerializeToNode(current, SettingsJson.Default.PaneSettings)!.AsObject();
    LocalSettingsFields.Apply(exported, null);
    Check((bool)exported["Clipboard"]!["Dedupe"]! == enabled && (string?)exported["Clipboard"]!["DedupeScope"] == scope.ToString(),
     "192 两个字段均可导出，旧端仍能读取开关");
    var restored = exported.Deserialize(SettingsJson.Default.PaneSettings)!.Clipboard;
    Check(restored.Dedupe == enabled && restored.DedupeScope == scope, "192 三档设置往返");
   }
  }
  checks+=await ModuleTests.Run(settings);
  checks+=await TranslationTests.Run(settings);
  checks+=FolderJumpSettingsTests.Run(settings);
  checks+=ArkeTests.Run();
  if(args is ["--settings"]){Console.WriteLine($"PASS settings assertions={checks}; realRegistry=0; systemClipboard=0");TestResults.Pass();return;}
  checks+=await RenameTests.Run(settings);
  checks+=await FolderListingTests.Run();
  checks+=await WinVTests.Run();
  checks+=await SelectionTests.Run();
  checks+=ReleaseTests.Run(settings);
  checks+=await PortableTests.Run(settings);
  checks+=Autostart099Tests.Run(settings);
  checks+=SingleInstanceTests.Run();
  checks+=SetupLaunchTests.Run();
  checks+=await SetupTests.Run(settings);
  checks+=await AgentSetupTests.Run(settings);
  checks+=UninstallTests.Run();
  checks+=await UpdateTests.Run();
  checks+=await MirrorUpdateTests.Run();
  checks+=await ReleaseNotes062Tests.Run(settings);
  Console.WriteLine($"PASS app assertions={checks}; systemClipboard=0; input=0");
  TestResults.Pass();
 }
 sealed class SceneFiles : IFileSelectionPlatform {
  public string[] Paths=[];
  public bool Editing(nint window)=>false;
  public IReadOnlyList<string> Read(nint window)=>Paths;
 }
 static async Task Selection148(){
  var platform=new Fake{Failure=SelectionFailure.None};
  var files=new SceneFiles();
  var dialog=new FileDialogInfo(123,1,2,3,4,true,false,false,null,null,true,"Fixture");
  bool enabled=true;int probes=0;
  var reader=new SelectionReader(platform,()=>true,files:new(files),readDialog:window=>{
   probes++;return enabled&&window==dialog.Dialog?dialog:null;
  });
  var selected=await reader.ReadAsync(default);
  Check(selected is {Failure:SelectionFailure.None, Text:null, Files:null, SourceWindow:123} &&
   selected.Dialog==dialog&&platform.Calls.Count==0,"dialog bypasses text and clipboard");
  files.Paths=[@"D:\fixture.txt"];
  selected=await reader.ReadAsync(default);
  Check(selected.Files==files.Paths&&selected.Dialog==null&&probes==1&&platform.Calls.Count==0,"files take priority");
  files.Paths=[];enabled=false;
  selected=await reader.ReadAsync(default);
  Check(selected.Dialog==null&&selected.Text=="direct"&&platform.Calls.SequenceEqual(["direct"]),"disabled reads selection");
  Console.WriteLine($"PASS 148 selection assertions={checks}");
 }
 sealed class Fake:ISelectionPlatform {
  public const string Exe=@"D:\Tools\fixture.exe";
  public string? Program(nint window)=>window==Foreground?Exe:null;
  public List<string> Calls=[];public SelectionFailure Failure=SelectionFailure.Unsupported;public bool Changes=true,SnapshotFails;public int DirectDelay;public string Data="original-all-formats";uint sequence;
  public nint Foreground=>123;public uint Sequence=>sequence;
  public SelectionResult Direct(nint window){Calls.Add("direct");Thread.Sleep(DirectDelay);return new(Failure==SelectionFailure.None?"direct":null,window,Failure);}
  public object Snapshot(){Calls.Add("snapshot");if(SnapshotFails)throw new InvalidOperationException();return Data;}
  public void Copy(nint window){Calls.Add("copy");if(Changes){Data="selected";sequence++;}}
  public string ReadText(){Calls.Add("read");return Data;}
  public void Restore(object snapshot){Calls.Add("restore");Data=(string)snapshot;sequence++;}
  public void Release(object snapshot)=>Calls.Add("release");
 }
}
