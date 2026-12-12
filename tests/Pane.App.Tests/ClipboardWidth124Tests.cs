using System.Text.Json;
using System.Text.Json.Nodes;
using Pane.Hosting;
using Pane.Services.Cloud;
using Pane.Settings;

// issue 124：剪贴板拖动左右边缘自由调宽。只守关键状态：PanelWidth 默认 / 旧文件缺字段读出 0、存盘整理与读出夹逼、
// 点档位 / 双击归零后回到档位、本机专属不同步不导出，以及拖动几何（320 ～ 屏幕 90%、拖左边缘右边不动、夹进工作区）。
// 纯逻辑，不开窗口、不碰真实剪贴板和全局输入；手感以目测为准
internal static class ClipboardWidth124Tests
{
    internal static int Run(PaneSettings settings)
    {
        int count=0;
        void Check(bool ok,string name){count++;if(!ok)throw new Exception("124: "+name);}

        // 1. 默认 0 = 沿用三档；三档宽度不变
        var c=settings.Clipboard;
        Check(c.PanelWidth==0&&c.Width==ClipWidth.Standard&&c.EffectiveWidth()==372,"默认沿用标准档 372");
        Check(ClipboardSettings.PresetWidth(ClipWidth.Compact)==320&&ClipboardSettings.PresetWidth(ClipWidth.Standard)==372&&ClipboardSettings.PresetWidth(ClipWidth.Wide)==456,"三档 320 / 372 / 456");
        Check((c with{Width=ClipWidth.Wide}).EffectiveWidth()==456&&(c with{Width=ClipWidth.Compact}).EffectiveWidth()==320,"未自定义时跟档位");

        // 2. 自定义宽度优先，读出时夹在 [320, 屏幕 90%]；屏幕窄到放不下 320 时以屏幕为准
        Check((c with{PanelWidth=700}).EffectiveWidth()==700,"自定义宽度优先");
        Check((c with{PanelWidth=700.4}).EffectiveWidth()==700,"取整");
        Check((c with{PanelWidth=2000}).EffectiveWidth(1920*0.9)==1728,"超过屏幕 90% 时夹到 90%");
        Check((c with{PanelWidth=200}).EffectiveWidth()==320,"过窄夹到 320");
        Check((c with{PanelWidth=600}).EffectiveWidth(300)==300,"屏幕放不下 320 时以屏幕为准");
        Check((c with{PanelWidth=double.NaN}).EffectiveWidth()==372&&(c with{PanelWidth=-5}).EffectiveWidth()==372,"无效值沿用档位");

        // 3. 存盘整理：非数 / 负数 / 无穷记作 0，过小夹到 320，过大夹到 8192
        Check(ClipboardSettings.NormalizePanelWidth(double.NaN)==0&&ClipboardSettings.NormalizePanelWidth(double.PositiveInfinity)==0&&ClipboardSettings.NormalizePanelWidth(-1)==0&&ClipboardSettings.NormalizePanelWidth(0)==0,"无效值记作 0");
        Check(ClipboardSettings.NormalizePanelWidth(100)==320&&ClipboardSettings.NormalizePanelWidth(99999)==8192&&ClipboardSettings.NormalizePanelWidth(512.6)==513,"夹逼与取整");

        // 4. 旧设置文件没有 PanelWidth：读出 0；存入的自定义宽度能存回读出；存盘时整理无效值
        var json=JsonNode.Parse(JsonSerializer.Serialize(settings,SettingsJson.Default.PaneSettings))!.AsObject();
        json["Clipboard"]!.AsObject().Remove("PanelWidth");
        var legacy=JsonSerializer.Deserialize(json.ToJsonString(),SettingsJson.Default.PaneSettings)!;
        Check(legacy.Clipboard.PanelWidth==0&&legacy.Clipboard.EffectiveWidth()==372,"旧设置缺字段读出 0");
        var dir=Path.Combine(AppContext.BaseDirectory,"results","clipboard-width-124");
        if(Directory.Exists(dir))Directory.Delete(dir,true);
        var store=new SettingsStore(dir,settings);
        store.Save(settings with{Clipboard=settings.Clipboard with{PanelWidth=640.2,PanelHeight=500}});
        store.Load();
        Check(store.Current.Clipboard.PanelWidth==640&&store.Current.Clipboard.EffectiveWidth()==640,"自定义宽度存回读出");
        store.Save(store.Current with{Clipboard=store.Current.Clipboard with{PanelWidth=double.NaN}});
        store.Load();
        Check(store.Current.Clipboard.PanelWidth==0,"存盘时无效值记作 0");

        // 5. 双击边缘 / 设置里点档位：PanelWidth 归零，回到所选档位（视图 SaveWidth(0)、设置页 Seg 同时写 Width 与 PanelWidth=0）
        store.Save(store.Current with{Clipboard=store.Current.Clipboard with{PanelWidth=900,Width=ClipWidth.Wide}});
        store.Save(store.Current with{Clipboard=store.Current.Clipboard with{PanelWidth=0}});
        Check(store.Current.Clipboard.EffectiveWidth()==456,"双击归零回到加宽档");
        store.Save(store.Current with{Clipboard=store.Current.Clipboard with{PanelWidth=900}});
        store.Save(store.Current with{Clipboard=store.Current.Clipboard with{Width=ClipWidth.Compact,PanelWidth=0}});
        store.Load();
        Check(store.Current.Clipboard.PanelWidth==0&&store.Current.Clipboard.EffectiveWidth()==320,"点档位立刻生效");
        Directory.Delete(dir,true);

        // 6. 本机专属：同 PanelHeight 不同步、导出时剔除、导入时保留本机值；档位 Width 照旧同步
        Check(SyncData.IsLocal("Clipboard.PanelWidth")&&SyncData.IsLocal("Clipboard.PanelHeight")&&!SyncData.IsLocal("Clipboard.Width"),"自定义宽度不同步、档位同步");
        var exported=JsonNode.Parse("""{"Clipboard":{"PanelWidth":800,"Width":"Wide"}}""")!.AsObject();
        LocalSettingsFields.Apply(exported,null);
        Check(exported["Clipboard"]!["PanelWidth"] is null&&exported["Clipboard"]!["Width"]!.GetValue<string>()=="Wide","导出时剔除自定义宽度");
        var imported=JsonNode.Parse("""{"Clipboard":{"PanelWidth":1200}}""")!.AsObject();
        LocalSettingsFields.Apply(imported,JsonNode.Parse("""{"Clipboard":{"PanelWidth":520}}""")!.AsObject());
        Check(imported["Clipboard"]!["PanelWidth"]!.GetValue<double>()==520,"导入时保留本机宽度");

        // 7. 拖动几何（GlassPanel.ResizeWidthTo）：工作区 1920 DIP，面板在 anchorX=1000、宽 372
        const double work=1920;
        var r=PanelResize.Width(600,372,1000,work,keepRight:false);
        Check(r.Width==600&&r.AnchorX==1000,"拖右边缘：左边不动");
        r=PanelResize.Width(600,372,1000,work,keepRight:true);
        Check(r.Width==600&&r.AnchorX==1000+372-600,"拖左边缘：右边不动");
        r=PanelResize.Width(100,372,1000,work,keepRight:true);
        Check(r.Width==320&&r.AnchorX==1000+372-320,"最窄 320，右边仍不动");
        r=PanelResize.Width(5000,372,100,work,keepRight:false);
        Check(r.Width==1728&&r.AnchorX==100,"最宽屏幕工作区 90%");
        r=PanelResize.Width(1700,372,200,work,keepRight:true);
        Check(r.Width==1700&&r.AnchorX==PanelResize.Edge,"往左拉到工作区边缘：夹进工作区留 8");
        r=PanelResize.Width(1000,372,1500,work,keepRight:false);
        Check(r.Width==1000&&r.AnchorX==work-8-1000,"往右拉出工作区：整体左移、右边留 8");
        r=PanelResize.Width(double.NaN,372,1000,work,keepRight:true);
        Check(r.Width==372&&r.AnchorX==1000,"无效请求保持原宽");
        r=PanelResize.Width(600,372,10,280,keepRight:false);
        Check(r.Width==252&&r.AnchorX==10,"工作区窄于 320 时以 90% 为准");

        // 8. 拖动位移换算：左边缘往左（负位移）变宽，右边缘往右变宽
        Check(PanelResize.Dragged(372,-100,fromStart:true)==472&&PanelResize.Dragged(372,100,fromStart:false)==472,"左右边缘位移方向");
        Check(PanelResize.Dragged(640,50,fromStart:true)==590&&PanelResize.Dragged(640,50,fromStart:false)==690,"上下边缘位移方向不变");
        return count;
    }
}
