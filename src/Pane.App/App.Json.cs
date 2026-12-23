// JSON 工具的接线（设计负责人，2026-12-23，issue 135）：从启动器（json）、剪贴板条目、超级面板打开。docs/design.md「JSON 工具」。
using Pane.Contracts;
using Pane.Localization;
using Pane.Services.Modules;
using Pane.Views;
namespace Pane;
public sealed partial class App
{
    /// <summary>
    /// 打开 JSON 工具。<paramref name="text"/> 为 null 时不带内容（窗口已开着就只提到前面，不清掉里面的文字）；
    /// <paramref name="source"/> 是来源小字。从剪贴板进入时在剪贴板原来的位置打开，从超级面板进入时在鼠标旁边。
    /// </summary>
    public void ShowJson(string? text,string? source,bool atClipboard=false,bool atPointer=false)
    {
        (int X,int Y)? at=null;
        if(atClipboard&&panels.TryGetValue("clipboard",out var clip)&&clip.Shown)at=clip.Origin;
        else if(atPointer){Native.GetCursorPos(out var p);at=(p.X+12,p.Y+12);}
        Present(SecondaryId.Json,Strings.Module_Json_Name,()=>new JsonView(secondaryActions!),v=>((JsonView)v).Open(text,source),at);
    }

    // 剪贴板里 Ctrl+B 由分词和 JSON 工具共用：有一个启用就让原生层接管这个键
    bool wordsKey,jsonKey;
    void SetClipboardToolKey(bool? words=null,bool? json=null)
    {
        wordsKey=words??wordsKey;jsonKey=json??jsonKey;
        if(!demo)Pane.Services.PanelKeyRouter.SetWordsEnabled(wordsKey||jsonKey);
    }

    sealed class JsonModule(App app):ICapabilityModule
    {
        public ModuleInfo Info {get;}=new(ModuleIds.Json,ModuleCategory.Clipboard,"braces",false,
            [new(ModuleIds.Clipboard,DependencyKind.Optional),new(ModuleIds.Launcher,DependencyKind.Optional),new(ModuleIds.SuperPanel,DependencyKind.Optional)]);
        public Task StartAsync(CancellationToken token){app.SetClipboardToolKey(json:true);return Task.CompletedTask;}
        public Task StopAsync(CancellationToken token){app.RemoveSecondary(SecondaryId.Json);app.SetClipboardToolKey(json:false);return Task.CompletedTask;}
    }

    // 设计预览（样本全是编的，和原型 json.html 同一批）
    void DesignJson(string? query)
    {
        string text=query??Environment.GetEnvironmentVariable("PANE_DESIGN_JSON") switch
        {
            "bad"=>"{\n  \"name\": \"收货服务\",\n  \"port\": 8080,\n  \"retry\": {\n    \"times\": 3\n    \"delay\": 500\n  },\n  \"hosts\": [\"10.0.0.1\", \"10.0.0.2\"]\n}", // 不翻译：演示数据
            "esc"=>"\"{\\\"event\\\":\\\"pay\\\",\\\"user\\\":{\\\"id\\\":42,\\\"name\\\":\\\"\\\\u5f20\\\\u4f1f\\\"},\\\"ok\\\":true}\"",
            "uni"=>"错误信息：\\u6570\\u636e\\u5e93\\u8fde\\u63a5\\u8d85\\u65f6\\uff0c\\u8bf7\\u7a0d\\u540e\\u91cd\\u8bd5", // 不翻译：演示数据
            "empty"=>"",
            "big"=>"["+string.Join(",",Enumerable.Range(0,20000).Select(i=>$"{{\"id\":{i},\"name\":\"\\u4e2d\\u6587{i}\",\"tags\":[1,2,3]}}"))+"]",
            _=>"{\"code\":0,\"message\":\"\\u8bf7\\u6c42\\u6210\\u529f\",\"data\":{\"order_id\":20261223000000017,\"amount\":128.50,\"paid\":true,\"customer\":{\"name\":\"\\u738b\\u5c0f\\u660e\",\"city\":\"\\u4e0a\\u6d77\",\"tags\":[\"\\u65b0\\u5ba2\",\"vip\"]},\"items\":[{\"sku\":\"A-1001\",\"title\":\"\\u6db2\\u6676\\u663e\\u793a\\u5668\",\"count\":1},{\"sku\":\"B-0220\",\"title\":\"HDMI 线\",\"count\":2}],\"coupon\":null,\"extra\":{}},\"trace_id\":\"7f3c9a10\"}", // 不翻译：演示数据
        };
        ShowJson(text,string.Format(Strings.Words_FromClipboardApp,"Microsoft Edge"));
    }
}
