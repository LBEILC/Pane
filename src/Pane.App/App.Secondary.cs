using Pane.Localization;
// 二级窗口（设计负责人）：文件、翻译、AI 对话、批量重命名。docs/design.md「启动器排法与二级窗口」。
// 和设置窗口同一套宿主：失去焦点不关、有任务栏按钮、可拖边框改大小；打开时才创建，关掉就释放（关之前记下位置和大小，
// 这次运行里再打开放回原处）。每种只开一个，再展开时复用并带上新的输入。Esc 不关窗口（视图自己处理），Ctrl+W / 关闭按钮 / Alt+F4 关。
using Pane.Contracts;
using Pane.Hosting;
using Pane.Settings;
using Pane.Views;
namespace Pane;
public sealed partial class App
{
    /// <summary>文件窗口用的搜索服务。工程在 021 里赋真实实现（要在创建启动器之前赋值）；演示模式用假数据。</summary>
    public IFileSearch? Files {get;set;}
    /// <summary>批量重命名（040）：读资源管理器 / 桌面里选中的文件、改名。工程赋真实实现（在创建启动器之前）；演示模式用假服务。</summary>
    public IFileSelection? FileSelection {get;set;}
    public IBatchRenamer? Renamer {get;set;}
    /// <summary>网页搜索建议（037）：启动器用关键字搜网页时取。工程赋真实实现；演示模式用假服务。</summary>
    public IWebSuggestions? WebSuggestions {get;set;}
    /// <summary>终端命令历史（037）：设置页「清空」用。工程赋真实实现。</summary>
    public ITerminalHistory? TerminalHistory {get;set;}
    enum SecondaryId { Files, Translate, Chat, Rename, Timer, Reminder, Words, Json, Memo, Image, Ocr, AgentConfirm }   // Image：识别图片（162），AI 对话窗口的图片模式，和 AI 对话分开   // Reminder：定时关机的到点前提醒（058），不是二级窗口，借这张表逐帧推进和释放；AgentConfirm：Agent 确认面板（PANE-100），同上
    readonly Dictionary<SecondaryId,GlassPanel> secondaries=[];
    readonly Dictionary<SecondaryId,(int X,int Y,double W,double H)> secondaryBounds=[];
    // 销毁窗口前要做的退订（关窗口、能力停用两条路径都调用）
    readonly Dictionary<SecondaryId,Action> secondaryRelease=[];
    ISelectionActions? secondaryActions;

    void WireSecondary(LauncherView launcher,ISelectionActions actions)
    {
        secondaryActions=actions;
        if(demo)Files??=new Pane.DesignData.FileSearchSample();
        if(demo){var rename=new Pane.DesignData.RenameSample();FileSelection??=rename;Renamer??=rename;WebSuggestions??=new Pane.DesignData.WebSuggestionsSample();}
        launcher.Files=Files;
        launcher.Opening+=window=>launcherFolder=ExplorerFolder(window);   /* issue 126：呼出前的资源管理器文件夹 */
        launcher.OpenFiles+=(q,focus)=>ShowFiles(q,focus,null,launcherFolder);
        launcher.OpenTranslate+=text=>ShowTranslate(text);
        launcher.OpenChat+=(q,history)=>ShowChat(q,history);
        launcher.OpenImage+=(entry,q)=>ShowImage(entry,q,fromLauncher:true);   /* 162：带图片附件「识别图片」 */
        launcher.OpenRename+=(files,window)=>ShowRename(files,window);
        launcher.OpenTimer+=ShowTimer;   /* 058：「定时关机…」 */
        launcher.SetAppHotkey+=SetAppHotkey;   /* 122：Ctrl+K「设置快捷键」 */
        launcher.OpenMemo+=id=>ShowMemo(id,create:false);   /* 123：搜到的备忘录 */
        launcher.OpenJson+=(text,source)=>ShowJson(text,source);   /* issue 135：「json 内容」、像 JSON 的文字附件 */
        launcher.SaveMemo+=SaveToMemo;   /* 123：「bw 内容」 */
    }

    /// <summary>启动器 Ctrl+K「设置快捷键」（122）：没加过就先配一个没被占用的 Ctrl+Alt+字母，再打开 设置 → 快捷键，它的热键框直接进入录入。</summary>
    void SetAppHotkey(LauncherItem item)
    {
        // 任务 196：自带全局热键的 Pane 能力直接去 设置 → 快捷键 改它自己的那一行，不另加应用快捷键
        if(item.Id is "command:clipboard" or "command:memo" or "command:memo-new" or "command:app-library" or "screenshot" or "delay-screenshot" or "record-screen"){OpenSettings("hotkeys");return;}
        var s=Store.Current;
        if(!s.Launcher.AppHotkeys.Any(a=>a.AppId==item.Id))
            Store.Save(s with{Launcher=s.Launcher with{AppHotkeys=[..s.Launcher.AppHotkeys,new Pane.Settings.AppHotkey(item.Id,item.Title,SettingsView.SuggestAppHotkey(item.Title,s))]}});
        SettingsView.FocusAppHotkey=item.Id;
        OpenSettings("hotkeys");
    }

    public void ShowFiles(string query,string? focus)=>ShowFiles(query,focus,null,ExplorerFolder(Native.GetForegroundWindow()));
    /// <summary>dialog 不为 null：文件窗口为这个对话框选（对话框搜索的「查看全部」，任务 125）。near：当前目录，里面的结果靠前（issue 126）。</summary>
    void ShowFiles(string query,string? focus,FileDialogInfo? dialog,Task<string?> near)=>Present(SecondaryId.Files, Strings.Common_Files,()=>{
        var v=new FilesView(Files,secondaryActions!);
        // 打开 / 为对话框选了一项：记进搜索记忆；为对话框选完让对话框跳过去、关窗口（宿主在 App.DialogBar）
        v.Chosen+=(_,x)=>SearchMemory?.RecordFile(x.Query,x.Path);
        v.DialogPick+=(_,x)=>PickForDialog(v,x.Dialog,x.Folder,x.FileName,x.Confirm,x.Query,x.Path);
        return v;
    },v=>((FilesView)v).Open(query,focus,dialog,Store.Current.FolderJump.OpenOnEnter,near));
    /// <summary>打开设置并跳到某个分区（各处「去设置」，issue 11）。</summary>
    public void OpenSettings(string? section){Command("show-settings");if(section!=null&&settings?.View is SettingsView v)v.ShowSection(section);}
    public void ShowTranslate(string? text)=>Present(SecondaryId.Translate, Strings.Common_Translate,NewTranslateView,v=>((TranslateView)v).Open(text));
    /// <summary>对照阅读（PANE-47）：原文和已有的译文一起放进翻译窗口，不重新请求；<paramref name="provider"/> 是那次实际的服务名（署名）。</summary>
    internal void ShowTranslate(string text,string translated,string? provider)=>Present(SecondaryId.Translate, Strings.Common_Translate,NewTranslateView,v=>((TranslateView)v).Open(text,translated,provider));
    TranslateView NewTranslateView(){var v=new TranslateView(Ai,secondaryActions!);v.OpenSettings+=section=>OpenSettings(section);return v;}
    public void ShowChat(string? question,IReadOnlyList<AiChatMessage>? history)=>Present(SecondaryId.Chat, Strings.Common_AiChat,()=>new ChatView(Ai,secondaryActions!),v=>((ChatView)v).Open(question,history));
    /// <summary>识别图片（162，issue 37）：剪贴板图片条目 / 复制的图片文件、启动器图片附件。拿不到图片文件就不开。</summary>
    public void ShowImage(ClipEntry entry,string? question,bool fromLauncher)
    {
        if(ChatView.ImagePathOf(entry) is not {} path)return;
        Present(SecondaryId.Image, Strings.Image_Title,()=>new ChatView(Ai,secondaryActions!,Store){ImageMode=true},
            v=>((ChatView)v).OpenImage(path,entry.ImageWidth,entry.ImageHeight,fromLauncher?Strings.Image_FromLauncher:Strings.Words_FromClipboard,question));
    }
    public void ShowChatDraft(string draft)=>Present(SecondaryId.Chat, Strings.Common_AiChat,()=>new ChatView(Ai,secondaryActions!),v=>((ChatView)v).SetDraft(draft));

    /// <summary>
    /// 批量重命名：<paramref name="files"/> 给了就用它（超级面板读到的选中文件、启动器的文件附件）；
    /// 没给就读 <paramref name="window"/>（呼出启动器之前那个资源管理器窗口）里选中的文件。都没有也打开，窗口里可以添加或拖进来。
    /// </summary>
    public async void ShowRename(IReadOnlyList<string>? files,nint window)
    {
        if(closing||!AllowModule(ModuleIds.Rename)||Renamer is not { } renamer)return;
        if(files is null&&window!=0&&FileSelection is { } selection)
        {
            try{files=await selection.ReadAsync(window,CancellationToken.None);}
            catch(Exception e){ReportFailure(Strings.Files_ReadSelection,e);}
        }
        Present(SecondaryId.Rename, Strings.Common_Rename,()=>new RenameView(renamer),v=>((RenameView)v).Open(files??[]));
    }

    // 超级面板：自动翻译 / 翻译结果按 Tab 到翻译窗口；「问 AI」打开对话窗口并带上选中文字；选中文件时「批量重命名」
    void WireSuper(SuperView super){super.OpenTranslate+=text=>ShowTranslate(text);super.OpenChat+=text=>ShowChatDraft(text);super.OpenRename+=files=>ShowRename(files,0);
        super.OpenToolWithText += (id, text) =>
        {
            if (id == SuperActionIds.Words) ShowWords(text, null, false);
            else if (id == SuperActionIds.Json) ShowJson(text, Strings.Words_FromSelection, atPointer: true);
            else if (id == SuperActionIds.Memo) SaveToMemo(text);
        };
        // 常用面板的小工具和「添加」（148）
        super.OpenTool+=id=>{switch(id){case "clipboard":Command("show-clipboard");break;case "launcher":Command("show-launcher");break;case "memo":ShowMemo(null,true);break;case "memo_open":ShowMemo(null,false);break;case "files":ShowFiles("",null);break;case "settings":OpenSettings("superpanel");break;case "screenshot":Screenshot?.Request(ScreenshotSource.SuperPanel);break;}};}

    /// <param name="at">新建窗口时放到这里（物理像素，玻璃左上角），代替上次记下的位置（分词：剪贴板原来的位置、鼠标附近）。</param>
    void Present(SecondaryId id,string name,Func<Microsoft.UI.Xaml.Controls.UserControl> make,Action<IPanelView> open,(int X,int Y)? at=null)
    {
        if(closing)return;
        var owner=id switch { SecondaryId.Files=>ModuleIds.Launcher, SecondaryId.Rename=>ModuleIds.Rename, SecondaryId.Timer=>ModuleIds.PowerTimer, SecondaryId.Words=>ModuleIds.Words, SecondaryId.Json=>ModuleIds.Json, SecondaryId.Memo=>ModuleIds.Memo, SecondaryId.Ocr=>ModuleIds.Screenshot, SecondaryId.Translate=>ModuleIds.Translation, _=>ModuleIds.Ai };
        if(!AllowModule(owner))return;
        if(!secondaries.TryGetValue(id,out var panel)){
            var view=make();var sv=(ISecondaryView)view;
            panel=new GlassPanel(name,view,sv,Glass,true,true,sv.MinimumSize){EscapeHides=false};
            WatchFrames(panel);
            if(secondaryBounds.TryGetValue(id,out var b)){panel.Width=b.W;panel.Height=b.H;panel.RememberedOrigin=(b.X,b.Y);}
            if(at!=null)panel.RememberedOrigin=at;
            // 关窗口时要退订：原生 XAML 在内容岛释放后仍会抓着视图外壳，视图再经这个处理函数抓着宿主，宿主连同整套玻璃材质都回收不了（每开关一次 1～2 MiB）
            EventHandler<bool> topmost=(_,on)=>panel.SetTopmost(on);sv.TopmostChanged+=topmost;secondaryRelease[id]=()=>sv.TopmostChanged-=topmost;
            var host=panel;
            host.Hidden+=(_,_)=>{
                secondaryBounds[id]=(host.Origin.X,host.Origin.Y,host.Width,host.Height);
                if(secondaryRelease.Remove(id,out var release))release();
                secondaries.Remove(id);if(current==host)current=null;host.Dispose();ReclaimAfterSettings();
            };
            panel.Prepare();secondaries[id]=panel;
        }
        // 从启动器 / 超级面板展开：那两个面板先收起
        foreach(var p in panels.Values)if(!KeepPinned(p))p.Hide();
        open(panel.View);
        current=panel;
        panel.BringToFront(activate:!demo&&Environment.GetEnvironmentVariable("PANE_VERIFY")!="1");
    }

    void HideSecondaries(){foreach(var w in secondaries.Values.ToArray())w.Hide();}
    void TickSecondaries(){foreach(var w in secondaries.Values.ToArray())w.Tick();}
    bool SecondariesSettled=>secondaries.Values.All(w=>w.Settled);

    // 设计预览：PANE_DESIGN_OPEN=files|translate|chat|rename 就绪后直接打开对应窗口（带上 PANE_DESIGN_QUERY；rename 的 QUERY=empty 打开空窗口）
    bool designOpened;
    void DesignOpen()
    {
        if(designOpened||!demo)return;designOpened=true;
        var q=Environment.GetEnvironmentVariable("PANE_DESIGN_QUERY");
        switch(Environment.GetEnvironmentVariable("PANE_DESIGN_OPEN")){
            case "files":ShowFiles(q??"报价",null);break; // 不翻译：演示数据
            case "files-recent":ShowFiles("",null);break;   /* PANE-30：未输入时的最近文件 */
            case "clipboard":Command("show-clipboard");break;
            case "settings":Command("show-settings");break;   /* 配合 PANE_DESIGN_SETTINGS 选分区 */
            case "dialog":ShowDialogBarDemo();break;
            case "dialog-files":ShowDialogFilesDemo();break;   /* 125：文件窗口「为对话框选」 */   /* 对话框搜索框（2026-11-23），PANE_DESIGN_DIALOG=save 看另存为 */
            case "launcher":Command("show-launcher");break;   /* 带上 PANE_DESIGN_QUERY 看启动器结果 */
            case "memo":DesignMemo(q);break;   /* 备忘录（123）：隔离数据目录里先放几条样例；QUERY=new 看新建一条，=seed 只放样例不开窗口（198：截设置页的标签） */
            case "translate":ShowTranslate(q??"Glassmorphism relies on background blur, translucency and a subtle highlight border.");break;
            case "screenshot":DesignScreenshot();break;
            case "ocr":DesignOcrResult();break;
            case "pin-translate":DesignPinTranslate();break;   /* 原位译文（PANE-47）：PANE_DESIGN_TRANSLATE 选状态，见 App.Translation.cs */   /* 提取文字窗口（PANE-46）：PANE_DESIGN_OCR_RESULT 选结果，见 App.ScreenshotText.cs */   /* 截图（165）：PANE_DESIGN_SCREENSHOT 选状态，见 App.ScreenshotDesign.cs */
            case "tray":{var m=GlassPanel.MonitorFromPoint(new GlassPanel.Point(),1);var info=new GlassPanel.MonitorInfo{Size=System.Runtime.InteropServices.Marshal.SizeOf<GlassPanel.MonitorInfo>()};GlassPanel.GetMonitorInfoW(m,ref info);ShowTrayMenu($"{info.Monitor.Right-140},{info.Monitor.Bottom-24}");break;}/* 演示：模拟任务栏右下角的托盘图标 */
            case "folder-jump":/* 演示：屏幕中间偏左上，像对话框文件名框的左下角 */
            {
                FolderJump??=new Pane.DesignData.FolderJumpSample();
                var m=GlassPanel.MonitorFromPoint(new GlassPanel.Point(),1);var info=new GlassPanel.MonitorInfo{Size=System.Runtime.InteropServices.Marshal.SizeOf<GlassPanel.MonitorInfo>()};GlassPanel.GetMonitorInfoW(m,ref info);
                ShowFolderJump(new FolderJumpRequest(0,info.Monitor.Left+(info.Monitor.Right-info.Monitor.Left)/3,info.Monitor.Top+(info.Monitor.Bottom-info.Monitor.Top)/3));
                break;
            }
            case "timer":ShowTimer();break;   /* 058：PANE_DESIGN_TIMER=分钟数 先定一个 */
            case "agent-confirm":DesignAgentConfirm();break;   /* PANE-100：Agent 确认面板，PANE_DESIGN_CONFIRM 选样本（见 App.AgentConfirm.cs） */
            case "words":   /* 093：带上 PANE_DESIGN_QUERY（默认一段地址）；PANE_DESIGN_WORDS=clipboard 时按从剪贴板进入写来源 */
                Words??=new Pane.DesignData.TextSegmenterSample();
                ShowWords(q??"收货地址：上海市浦东新区张江路 123 号 4 栋 501 室，电话 138 0013 8000，邮编 201203。\n收件人：王小明（工作日 9:00-18:00 在）","微信",Environment.GetEnvironmentVariable("PANE_DESIGN_WORDS")=="clipboard"); // 不翻译：演示数据
                break;
            case "json":DesignJson(q);break;   /* issue 135：PANE_DESIGN_JSON 选样本（log、bad、esc、uni、empty），QUERY 给内容 */
            case "rename":
                ShowRename(q=="empty"?[]:Pane.DesignData.RenameSample.Photos,0);
                if(q!="empty"&&secondaries.TryGetValue(SecondaryId.Rename,out var rw))((RenameView)rw.View).UseRules(Pane.DesignData.RenameSample.SampleRules);
                break;
            case "image":ShowImage(new("demo-image",ClipKind.Image,null,null,new(q),1280,860,"微信",null,DateTimeOffset.Now,false,q),null,false);break;   /* 162：QUERY 给图片路径 */ // 不翻译：演示数据
            case "chat":ShowChat(q,q==null?[new(AiChatRole.User,"玻璃上的文字怎么保持清晰"),new(AiChatRole.Assistant,"让玻璃上的文字保持清晰，主要靠三件事：背景要糊、底色要压、文字要够实。\n\n- 模糊半径不低于 30 像素，背后的细节糊掉，文字才不打架；\n- 深色主题加一层深色着色（约 40%），亮壁纸也压得住；\n- 正文用不透明的文字色，`主题色` 只用在小面积的强调上。")]:null);break; // 不翻译：演示数据
        }
    }
}
