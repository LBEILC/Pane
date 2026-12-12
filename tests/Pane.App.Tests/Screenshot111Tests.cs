using Pane.Views.Screenshot;
using Windows.Foundation;

// issue 111：副屏截图时标注画到画布外。只守坐标换算：标注换到本屏局部坐标后，位置、包围盒、命中都和原来差同一个偏移，原标注不动；主屏（原点 0）不变。
internal static class Screenshot111Tests
{
    internal static int Run()
    {
        int count=0;
        void Check(bool ok,string name){count++;if(!ok)throw new Exception("111: "+name);}
        static bool Near(double a,double b)=>Math.Abs(a-b)<1e-9;
        // Windows.Foundation.Rect 内部存 float，虚拟桌面坐标大时差在 1e-4 级，按像素看足够
        static bool SameRect(Rect a,Rect b,double dx,double dy)=>Math.Abs(a.X-dx-b.X)<1e-3&&Math.Abs(a.Y-dy-b.Y)<1e-3&&Math.Abs(a.Width-b.Width)<1e-3&&Math.Abs(a.Height-b.Height)<1e-3;

        // 副屏在主屏右边（issue 的布局）、左边、上方（原点为负）、主屏
        (double X,double Y)[] origins=[(2048,0),(-1920,0),(0,-1080),(-2560,-300),(0,0)];
        foreach(var (ox,oy) in origins)
        {
            string at=$"@({ox},{oy})";
            foreach(var kind in new[]{MarkTool.Rect,MarkTool.Ellipse,MarkTool.Arrow,MarkTool.Pen,MarkTool.Highlighter,MarkTool.Text,MarkTool.Number,MarkTool.Mosaic})
            {
                // 画在这块屏里 (100, 80) ～ (420, 260) 的一笔（虚拟桌面物理像素）
                var mark=new ScreenMark{Kind=kind,X1=ox+100,Y1=oy+80,X2=ox+420,Y2=oy+260,Color=2,Level=1,Scale=1.5,Text="注",Number=3,Brush=kind==MarkTool.Mosaic};
                if(kind is MarkTool.Pen or MarkTool.Highlighter or MarkTool.Mosaic) mark.Points=[new(ox+100,oy+80),new(ox+260,oy+200),new(ox+420,oy+260)];
                var before=mark.Clone();
                var local=mark.ToLocal(ox,oy);

                Check(Near(local.X1,100)&&Near(local.Y1,80)&&Near(local.X2,420)&&Near(local.Y2,260),"端点换到本屏局部 "+kind+at);
                Check(local.Points.Count==mark.Points.Count&&local.Points.Zip(mark.Points).All(p=>Near(p.First.X,p.Second.X-ox)&&Near(p.First.Y,p.Second.Y-oy)),"轨迹换到本屏局部 "+kind+at);
                Check(SameRect(mark.Bounds,local.Bounds,ox,oy),"包围盒只差偏移 "+kind+at);
                // 换完落在本屏画布 [0, 宽) × [0, 高) 里（2048 × 1152 的屏）
                var b=local.Bounds;
                Check(b.Left>=0&&b.Top>=0&&b.Right<=2048&&b.Bottom<=1152,"落在本屏画布里 "+kind+at);
                // 命中：在虚拟桌面坐标点原标注 = 在局部坐标点换后的标注
                foreach(var (hx,hy) in new[]{(100.0,80.0),(260.0,200.0),(420.0,260.0),(260.0,170.0),(700.0,700.0)})
                    Check(mark.Hit(ox+hx,oy+hy)==local.Hit(hx,hy),$"命中一致 {kind}{at} ({hx},{hy})");
                // 原标注不动（命中测试、拖动、撤销都还按虚拟桌面坐标）；副本的轨迹是另一份列表
                Check(mark.X1==before.X1&&mark.Y1==before.Y1&&mark.X2==before.X2&&mark.Y2==before.Y2&&mark.Points.SequenceEqual(before.Points),"原标注不动 "+kind+at);
                Check(mark.Points.Count==0||!ReferenceEquals(mark.Points,local.Points),"轨迹不共用 "+kind+at);
                // 其余属性照抄
                Check(local.Kind==kind&&local.Color==mark.Color&&local.Level==mark.Level&&Near(local.Scale,mark.Scale)&&local.Text==mark.Text&&local.Number==mark.Number&&local.Brush==mark.Brush,"属性照抄 "+kind+at);
            }
        }

        // 拖动后再换：先在虚拟桌面里挪，再换局部，等于换完再挪
        {
            var m=new ScreenMark{Kind=MarkTool.Arrow,X1=2148,Y1=80,X2=2400,Y2=300};
            m.Offset(15,-7);
            var local=m.ToLocal(2048,0);
            Check(Near(local.X1,115)&&Near(local.Y1,73)&&Near(local.X2,367)&&Near(local.Y2,293),"拖动后换局部");
        }
        return count;
    }
}
