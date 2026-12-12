using Pane.Settings;
using Pane.Views.Launcher;

// issue 115（PANE-45）：主板块没有结果时临时展开折叠的板块。只守判定规则：有主结果照折叠、没主结果临时展开、
// 用户这次亲手折叠的不被盖掉、隐藏永远隐藏、主板块不被自动展开。界面怎么画以目测为准
internal static class Launcher115Tests
{
    internal static int Run()
    {
        int count=0;
        void Check(bool ok,string name){count++;if(!ok)throw new Exception("115: "+name);}
        const LauncherSectionMode Shown=LauncherSectionMode.Shown,Collapsed=LauncherSectionMode.Collapsed,Hidden=LauncherSectionMode.Hidden;
        string[] folding=[LauncherSectionKeys.Actions,LauncherSectionKeys.Files,LauncherSectionKeys.Notes];
        // 主结果依次是：直达、定时、算式、应用、系统设置
        static bool NoPrimary(params (LauncherSectionMode,int)[] p)=>!LauncherFold.HasPrimaryResults(p);

        // 1. 应用有结果：折叠的照折叠
        bool appsHit=NoPrimary((Shown,0),(Shown,0),(Shown,0),(Shown,5),(Shown,0));
        Check(!appsHit,"应用有结果算主结果");
        foreach(var k in folding) Check(LauncherFold.Effective(k,Collapsed,null,appsHit)==Collapsed,"有主结果保持折叠 "+k);
        Check(!NoPrimary((Shown,0),(Shown,0),(Shown,1),(Hidden,0),(Shown,0))&&!NoPrimary((Shown,1),(Shown,0),(Shown,0),(Shown,0),(Shown,0))&&!NoPrimary((Shown,0),(Shown,0),(Shown,0),(Shown,0),(Shown,2)),"算式、直达、系统设置有结果也算主结果");

        // 2. 主板块全空：折叠的临时展开
        bool empty=NoPrimary((Shown,0),(Shown,0),(Shown,0),(Shown,0),(Shown,0));
        Check(empty,"主板块全空");
        foreach(var k in folding) Check(LauncherFold.Effective(k,Collapsed,null,empty)==Shown,"主板块全空临时展开 "+k);

        // 3. 应用设为隐藏（或折叠着）、其他主板块也没结果：同样临时展开；隐藏 / 折叠的应用有项也不算主结果
        bool appsHidden=NoPrimary((Shown,0),(Shown,0),(Hidden,0),(Hidden,8),(Hidden,3));
        Check(appsHidden,"应用隐藏不算主结果");
        Check(LauncherFold.Effective(LauncherSectionKeys.Files,Collapsed,null,appsHidden)==Shown,"应用隐藏时文件临时展开");
        Check(NoPrimary((Shown,0),(Shown,0),(Shown,0),(Collapsed,8),(Shown,0)),"折叠着的应用不算主结果");

        // 4. 主板块恢复有结果（换了个能搜到应用的词）：回落折叠；设置本身没被改
        var setting=Collapsed;
        Check(LauncherFold.Effective(LauncherSectionKeys.Files,setting,null,true)==Shown&&LauncherFold.Effective(LauncherSectionKeys.Files,setting,null,false)==Collapsed&&setting==Collapsed,"有主结果后回落折叠");
        foreach(var k in folding) Check(LauncherFold.Effective(k,Shown,null,true)==Shown&&LauncherFold.Effective(k,Shown,null,false)==Shown,"显示的照显示 "+k);

        // 5. 这次打开期间点组名折叠过的：自动展开不盖掉；点过展开的照展开
        foreach(var k in folding)
        {
            Check(LauncherFold.Effective(k,Collapsed,true,true)==Collapsed,"手动折叠不被自动展开 "+k);
            Check(LauncherFold.Effective(k,Shown,true,true)==Collapsed,"显示的手动折叠后不被自动展开 "+k);
            Check(LauncherFold.Effective(k,Collapsed,false,false)==Shown,"手动展开照展开 "+k);
        }

        // 6. 隐藏永远隐藏：没主结果、点过组名都不让它出现
        foreach(var k in LauncherSectionKeys.All)
            Check(LauncherFold.Effective(k,Hidden,null,true)==Hidden&&LauncherFold.Effective(k,Hidden,false,true)==Hidden,"隐藏保持隐藏 "+k);

        // 7. 主板块本身（应用、系统设置）折叠了不被自动展开：用户折叠应用就是不想看
        Check(LauncherFold.Effective(LauncherSectionKeys.Applications,Collapsed,null,true)==Collapsed&&LauncherFold.Effective(LauncherSectionKeys.Settings,Collapsed,null,true)==Collapsed,"主板块不自动展开");
        return count;
    }
}
