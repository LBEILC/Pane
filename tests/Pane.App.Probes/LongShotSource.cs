using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

// 隐藏桌面里的独立进程窗口。先生成整页作为金样，再画当前视口和固定栏。
public sealed class LongShotSource : Form
{
    const int W=240, H=120, TopRows=8, BottomRows=6, Travel=192;
    readonly Bitmap page=new Bitmap(W,H+Travel,PixelFormat.Format32bppArgb);
    int offset;
    bool block;
    readonly string prefix;
    Bitmap fixture;
    int frameIndex, wheelCase, wheelMode;
    [DllImport("kernel32")] static extern uint SetErrorMode(uint mode);
    [DllImport("user32")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32")] static extern void NotifyWinEvent(uint ev,IntPtr hwnd,int obj,int child);

    LongShotSource(string golden)
    {
        prefix=golden;
        AutoScaleMode=AutoScaleMode.None;
        FormBorderStyle=FormBorderStyle.None;
        ShowInTaskbar=false;
        StartPosition=FormStartPosition.Manual;
        Bounds=new Rectangle(60,60,W,H);
        using(var g=Graphics.FromImage(page))
        using(var font=new Font("Segoe UI",15,GraphicsUnit.Pixel))
        {
            g.Clear(Color.White);
            for(int y=0;y<page.Height;y++)
                using(var pen=new Pen(Color.FromArgb(y%251,(y*17)%255,(y*71)%255))) g.DrawLine(pen,0,y,9,y);
            for(int y=10;y<page.Height-20;y+=45)
            {
                g.FillRectangle(Brushes.CornflowerBlue,120,y,60,12);
                g.FillEllipse(Brushes.DarkGreen,185,y,33,23);
                g.DrawString("Page "+y,font,Brushes.Black,17,y);
            }
            g.FillRectangle(Brushes.Orange,0,0,W,TopRows);
            g.FillRectangle(Brushes.DarkSlateBlue,0,page.Height-BottomRows,W,BottomRows);
        }
        page.Save(golden,ImageFormat.Png);
    }
    // 金样直接画整段文字和一个底栏。视口帧只移动正文，两个悬浮控件之间仍能看到滚动的字。
    public static void DrawFooterFixture(string prefix)
    {
        const int margin=20, step=17;
        for(int i=0;i<=4;i++)
        {
            bool whole=i==4;
            int h=whole ? H+3*step : H, offset=whole ? 0 : i*step;
            using(var frame=new Bitmap(W,h,PixelFormat.Format32bppArgb))
            using(var g=Graphics.FromImage(frame))
            using(var font=new Font("Segoe UI",12,GraphicsUnit.Pixel))
            {
                g.Clear(Color.White);
                g.SetClip(new Rectangle(margin,0,W-2*margin,h-25));
                for(int line=0;line<16;line++)
                {
                    int y=line*14-offset;
                    g.DrawString(line.ToString("D2")+"   "+(line*7907+139).ToString()+"   Message text",font,Brushes.Black,margin+1,y);
                    using(var ink=new SolidBrush(Color.FromArgb(32+line*8,52,76)))
                    {
                        g.FillRectangle(ink,margin,y,1,5);
                        g.FillRectangle(ink,W-margin-1,y,1,5);
                    }
                }
                g.ResetClip();
                g.FillEllipse(Brushes.DarkSlateGray,113,h-53,14,12);
                g.FillRectangle(Brushes.DarkSlateGray,95,h-37,50,9);
                g.FillEllipse(Brushes.DarkSlateGray,91,h-37,9,9);
                g.FillEllipse(Brushes.DarkSlateGray,140,h-37,9,9);
                g.DrawLine(Pens.White,107,h-33,133,h-33);
                g.FillRectangle(Brushes.Gainsboro,margin,h-25,W-2*margin,25);
                g.DrawString("Message",font,Brushes.DimGray,margin+5,h-21);
                // 留白中的细边框在顶部有一个接点，整条边框仍须延伸到长图末端。
                foreach(int x in new[]{2,W-3})
                {
                    g.DrawLine(Pens.Silver,x,0,x,h-1);
                    g.DrawLine(Pens.Gray,x,5,x,7);
                }
                frame.Save(prefix+i+".png",ImageFormat.Png);
            }
        }
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g=e.Graphics;
        if(fixture!=null) { g.DrawImageUnscaled(fixture,0,0); return; }
        g.DrawImageUnscaled(page,0,-offset);
        g.FillRectangle(Brushes.Orange,0,0,W,TopRows);
        g.FillRectangle(Brushes.DarkSlateBlue,0,H-BottomRows,W,BottomRows);
    }
    protected override void WndProc(ref Message m)
    {
        if(m.Msg==0x8003) { ShowFrame(m.WParam.ToInt32()); return; }
        if(m.Msg==0x8004) { wheelCase=m.WParam.ToInt32(); wheelMode=m.LParam.ToInt32(); return; }
        if(fixture!=null && (m.Msg==0x20a || m.Msg==0x20e))
        {
            int delta=(short)(m.WParam.ToInt64()>>16);
            bool horizontal=m.Msg==0x20e;
            bool shift=(m.WParam.ToInt64()&4)!=0;
            int direction=horizontal ? (delta>0?3:2) : shift ? (delta<0?3:2) : (delta>0?1:0);
            if(direction==wheelCase && wheelMode!=2 && (wheelMode!=1 || shift))
                ShowFrame(Math.Min(3,frameIndex+1));
            return;
        }
        if (m.Msg==0x8001) { offset=Math.Max(0,Math.Min(Travel,m.WParam.ToInt32())); Refresh(); NotifyWinEvent(0x800e,Handle,-4,0); return; }
        if (m.Msg==0x8002) { block=m.WParam!=IntPtr.Zero; return; }
        if (m.Msg==0x20a) { if(!block) offset=Math.Min(Travel,offset+32); Refresh(); return; }
        base.WndProc(ref m);
    }
    void ShowFrame(int index)
    {
        byte[] bytes=System.IO.File.ReadAllBytes(prefix+"."+index);
        if(fixture==null) fixture=new Bitmap(W,H,PixelFormat.Format32bppArgb);
        var bits=fixture.LockBits(new Rectangle(0,0,W,H),ImageLockMode.WriteOnly,PixelFormat.Format32bppArgb);
        try { Marshal.Copy(bytes,0,bits.Scan0,bytes.Length); } finally { fixture.UnlockBits(bits); }
        frameIndex=index;
        Refresh();
        NotifyWinEvent(0x800e,Handle,-4,0);
    }
    protected override void Dispose(bool disposing) { if(disposing){page.Dispose();if(fixture!=null)fixture.Dispose();} base.Dispose(disposing); }

    public static IntPtr Start(string golden)
    {
        SetErrorMode(3);
        using(var ready=new ManualResetEventSlim())
        {
            IntPtr handle=IntPtr.Zero;
            Exception failure=null;
            var t=new Thread(delegate()
            {
                try {
                    SetThreadDpiAwarenessContext(new IntPtr(-4));
                    Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
                    using(var form=new LongShotSource(golden))
                    {
                        form.Shown+=(s,e)=>{handle=form.Handle; ready.Set();};
                        Application.Run(form);
                    }
                }
                catch(Exception e) { if(handle==IntPtr.Zero){failure=e;ready.Set();}else Console.Error.WriteLine(e.Message); }
            });
            t.IsBackground=true; t.SetApartmentState(ApartmentState.STA); t.Start();
            if(!ready.Wait(5000)) throw new TimeoutException();
            if(failure!=null) throw failure;
            return handle;
        }
    }
}
