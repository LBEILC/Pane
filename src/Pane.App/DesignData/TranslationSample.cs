// 在线翻译与原位译文的演示服务（设计负责人，2026-12-09，PANE-47，任务 196）。只在演示模式（PANE_DEMO=1）且设了 PANE_DESIGN_TRANSLATE 时使用。
//   PANE_DESIGN_TRANSLATE = ok（默认：全部覆盖，其中一块排不下）/ partial（两块翻译失败）/ complex（背景复杂的块走卡片样式）/ fallback（整图倾斜，改开对照窗口）
//                         / mismatch（AI 块数对不上，改开对照窗口）/ credential / quota / ratelimit / network / aidisabled（整批失败；aidisabled = 选了 AI 但「AI」能力停用）
//                         / notext / unavailable / slow（翻译等 4 秒）
//   PANE_DESIGN_TRANSLATE_SOURCE = ai：署名显示 AI 翻译模型（默认显示在线服务商）
//   PANE_DESIGN_OPEN = pin-translate：在屏幕中间贴一张画出来的「导出设置」英文对话框，直接开始原位翻译
// 演示图用 GDI 画（不截屏、不读剪贴板），块的坐标、背景、文字色都是照着画的位置写死的。真实服务见 docs/specs/196-截图在线翻译与原位译文.md。
using System.Runtime.InteropServices;
using Pane.Contracts;
using Pane.Settings;

namespace Pane.DesignData;

internal sealed class TranslationSample : ITranslationService, ITranslationSetup, ILayoutRecognizer
{
    public static readonly TranslationSample Shared = new();
    static string Mode => Environment.GetEnvironmentVariable("PANE_DESIGN_TRANSLATE") ?? "ok";
    readonly Dictionary<TranslationVendor, string> secrets = new() { [TranslationVendor.Azure] = "3f9a1d0c7be24c21e" };   // 不翻译：演示数据

    public event EventHandler? Changed;

    static TranslationSettings Options => ((App)Microsoft.UI.Xaml.Application.Current).Store.Current.Ai.TranslationOptions;

    public TranslationProvider Current
    {
        get
        {
            var o = Options;
            // 演示：默认按在线翻译署名（设置页仍按设置显示）；PANE_DESIGN_TRANSLATE_SOURCE=ai 看 AI 翻译模型的署名
            bool ai = Environment.GetEnvironmentVariable("PANE_DESIGN_TRANSLATE_SOURCE") == "ai";
            return ai ? new(TranslationSource.Ai, o.Vendor, "DeepSeek-V3") : new(TranslationSource.Online, o.Vendor, VendorName(o.Vendor));   // 不翻译：演示数据
        }
    }

    /// <summary>厂商名（署名，不翻译）。</summary>
    internal static string VendorName(TranslationVendor vendor) => vendor switch
    {
        TranslationVendor.Youdao => "有道智云",   // 不翻译：厂商名
        TranslationVendor.DeepL => "DeepL",
        TranslationVendor.Libre => "LibreTranslate",
        _ => "Microsoft Translator",
    };

    // 「翻译」独立能力（任务 196）：选了 AI 而「AI」能力停用时报 AiDisabled；在线翻译不看 AI
    public TranslationStatus Status =>
        Options.Source == TranslationSource.Ai && !Pane.Views.ModuleGate.On(ModuleIds.Ai) ? TranslationStatus.AiDisabled
        : Current.Source == TranslationSource.Ai || Configured(Options.Vendor) ? TranslationStatus.Ready : TranslationStatus.NotConfigured;

    bool Configured(TranslationVendor vendor) => vendor switch
    {
        TranslationVendor.Youdao => secrets.ContainsKey(vendor) && Options.YoudaoAppId != null,
        TranslationVendor.Libre => Options.LibreUrl != null,
        _ => secrets.ContainsKey(vendor),
    };

    // ---------------- ITranslationSetup ----------------

    public string? SecretMask(TranslationVendor vendor) => secrets.TryGetValue(vendor, out var s) ? s[..4] + "…" + s[^4..] : null;

    public void SaveSecret(TranslationVendor vendor, string secret)
    {
        if (secret.Length == 0) secrets.Remove(vendor);
        else secrets[vendor] = secret.Length >= 8 ? secret : secret.PadRight(8, '0');
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task<string> TestAsync(TranslationVendor vendor, CancellationToken cancellationToken)
    {
        await Task.Delay(800, cancellationToken);
        if (!Configured(vendor)) throw new TranslationException(TranslationProblem.NotConfigured);
        return Mode switch
        {
            "credential" => throw new TranslationException(TranslationProblem.Credential, null, "401"),
            "quota" => throw new TranslationException(TranslationProblem.Quota, null, "403"),
            "network" => throw new TranslationException(TranslationProblem.Network),
            _ => "你好",   // 不翻译：演示数据
        };
    }

    // ---------------- ITranslationService ----------------

    public async IAsyncEnumerable<string> TranslateTextAsync(string text, string target, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Delay(500, cancellationToken);
        Throw();
        var lines = text.Split('\n').Select(l => Dictionary.TryGetValue(l.Trim(), out var t) ? t : l);
        yield return string.Join('\n', lines);
    }

    public async Task<TranslationBatchResult> TranslateBlocksAsync(TranslationRequest request, CancellationToken cancellationToken)
    {
        await Task.Delay(Mode == "slow" ? 4000 : 900, cancellationToken);
        Throw();
        if (Mode == "mismatch") throw new TranslationException(TranslationProblem.Mismatch);
        var items = request.Items.Select(i =>
        {
            if (Mode == "partial" && i.Id is 7 or 8) return new TranslatedItem(i.Id, null, TranslationProblem.Network);
            return new TranslatedItem(i.Id, Dictionary.TryGetValue(i.Text, out var t) ? t : i.Text);
        }).ToList();
        return new(items, Current, "en");
    }

    static void Throw()
    {
        switch (Mode)
        {
            case "credential": throw new TranslationException(TranslationProblem.Credential, null, "401");
            case "quota": throw new TranslationException(TranslationProblem.Quota, null, "403");
            case "ratelimit": throw new TranslationException(TranslationProblem.RateLimited, null, "429");
            case "network": throw new TranslationException(TranslationProblem.Network);
            case "aidisabled": throw new TranslationException(TranslationProblem.AiDisabled);
        }
    }

    // 不翻译：演示数据（英文原文 → 中文译文）
    static readonly Dictionary<string, string> Dictionary = new()
    {
        ["Export settings"] = "导出设置",
        ["Choose where exported files are saved and how existing files with the same name are handled."] = "选择导出文件的保存位置，以及如何处理同名的已有文件。",
        ["Destination folder"] = "目标文件夹",
        ["Browse…"] = "浏览…",
        ["Ext."] = "扩展名与格式选项",
        ["Overwrite existing files without asking"] = "直接覆盖已有文件，不再询问",
        ["Preview is not available for RAW images"] = "RAW 图片无法预览",
        ["Last export"] = "上次导出",
        ["2 minutes ago · 14 files"] = "2 分钟前 · 14 个文件",
        ["Tip: press Ctrl+E to repeat the last export"] = "提示：按 Ctrl+E 可重复上次导出",
        ["Cancel"] = "取消",
        ["Export"] = "导出",
        ["Hello"] = "你好",
    };

    // ---------------- ILayoutRecognizer ----------------

    public async Task<OcrLayout> RecognizeLayoutAsync(OcrRequest request, CancellationToken cancellationToken)
    {
        await Task.Delay(600, cancellationToken);
        if (Mode == "unavailable") return new(OcrRecognitionResult.FromSystem(null), []);
        if (Mode == "notext") return new(OcrRecognitionResult.FromSystem(""), []);
        double s = request.Image.Width / (double)Width;
        var blocks = Blocks.Select(b => Scale(b, s)).ToList();
        if (Mode == "complex") blocks = blocks.Select(b => b.Id is 0 or 5 ? b with { Backdrop = OcrBackdrop.Complex } : b).ToList();
        var text = string.Join('\n', blocks.Select(b => b.Text));
        var lines = blocks.SelectMany(b => b.Lines).ToList();
        var result = new OcrRecognitionResult(OcrOutcome.Text, text, OcrEngineKind.System, lines);
        return new(result, blocks, Mode == "fallback" ? 8.5 : 0);
    }

    static OcrBlock Scale(OcrBlock b, double s)
    {
        ScreenRect R(ScreenRect r) => new((int)Math.Round(r.X * s), (int)Math.Round(r.Y * s), (int)Math.Round(r.Width * s), (int)Math.Round(r.Height * s));
        return b with { Bounds = R(b.Bounds), LineHeight = b.LineHeight * s, Lines = b.Lines.Select(l => l with { Bounds = R(l.Bounds) }).ToList() };
    }

    // ---------------- 演示图（GDI 画，720 × 420 DIP，按屏幕缩放放大） ----------------

    const int Width = 720, Height = 420;
    const uint Dialog = 0xF3F3F3, Ink = 0x1B1B1B, Muted = 0x5F6368, Blue = 0x0067C0, White = 0xFFFFFF, Dark = 0x202124, DarkInk = 0xE8EAED, DarkMuted = 0x9AA0A6;

    static OcrBlock Block(int id, string text, int x, int y, int w, int h, double lineHeight, uint bg, uint fg, OcrBackdrop backdrop = OcrBackdrop.Solid, OcrAlign align = OcrAlign.Left, string[]? lines = null)
    {
        var parts = lines ?? [text];
        int lh = h / parts.Length;
        return new(id, text, new(x, y, w, h), parts.Select((p, i) => new OcrTextLine(p, new(x, y + i * lh, w, lh))).ToList(), lineHeight, bg, fg, backdrop, align);
    }

    // 不翻译：演示数据。坐标照 Draw 里画字的位置（DIP，左上角 + 字框）
    static readonly OcrBlock[] Blocks =
    [
        Block(0, "Export settings", 24, 18, 170, 30, 30, Dialog, Ink),
        Block(1, "Choose where exported files are saved and how existing files with the same name are handled.", 24, 58, 430, 40, 20, Dialog, Muted,
            lines: ["Choose where exported files are saved and how", "existing files with the same name are handled."]),
        Block(2, "Destination folder", 24, 116, 124, 20, 20, Dialog, Ink),
        Block(3, "Browse…", 476, 145, 88, 22, 20, Blue, White, align: OcrAlign.Center),
        Block(4, "Ext.", 640, 116, 30, 20, 20, Dialog, Muted),
        Block(5, "Overwrite existing files without asking", 50, 190, 270, 20, 20, Dialog, Ink),
        Block(6, "Preview is not available for RAW images", 40, 250, 312, 22, 20, 0xB8C0CC, 0x1B1B1B, OcrBackdrop.Complex),
        Block(7, "Last export", 478, 204, 90, 18, 18, Dark, DarkMuted),
        Block(8, "2 minutes ago · 14 files", 478, 228, 180, 22, 20, Dark, DarkInk),
        Block(9, "Tip: press Ctrl+E to repeat the last export", 24, 334, 330, 22, 20, 0x7A6CB0, White, OcrBackdrop.Gradient) with { Gradient = new(0x5B73C7, 0x8D6AA1) },
        Block(10, "Cancel", 500, 375, 50, 22, 20, White, Ink, align: OcrAlign.Center),
        Block(11, "Export", 622, 375, 52, 22, 20, Blue, White, align: OcrAlign.Center),
    ];

    /// <summary>画演示图：<paramref name="scale"/> = 屏幕缩放（1.5 = 150%）。返回 BGRA、不透明。</summary>
    internal static ScreenshotImage Draw(double scale)
    {
        int w = (int)Math.Round(Width * scale), h = (int)Math.Round(Height * scale);
        var bmi = new BitmapInfo { Size = 40, Width = w, Height = -h, Planes = 1, BitCount = 32 };
        nint dc = CreateCompatibleDC(0);
        nint dib = CreateDIBSection(dc, ref bmi, 0, out nint bits, 0, 0);
        nint old = SelectObject(dc, dib);
        try
        {
            {
                // 先在托管数组里画底色，再拷进位图，然后用 GDI 写字
                var px = new uint[w * h];
                int S(double v) => (int)Math.Round(v * scale);
                void Fill(double x, double y, double fw, double fh, uint rgb)
                {
                    for (int yy = Math.Max(0, S(y)); yy < Math.Min(h, S(y + fh)); yy++)
                        Array.Fill(px, rgb, yy * w + Math.Max(0, S(x)), Math.Max(0, Math.Min(w, S(x + fw)) - Math.Max(0, S(x))));
                }
                Fill(0, 0, Width, Height, Dialog);
                Fill(24, 140, 420, 32, 0xC8C8C8); Fill(25, 141, 418, 30, White);               // 输入框
                Fill(460, 140, 120, 32, Blue);                                               // 浏览按钮
                Fill(24, 192, 16, 16, 0x8A8A8A); Fill(25, 193, 14, 14, White);                // 复选框
                // 「照片」：一块有纹理的预览区（斜纹 + 色块），覆盖时不能填平
                for (int yy = S(224); yy < S(300); yy++)
                    for (int xx = S(24); xx < S(444); xx++)
                    {
                        int k = (int)((xx + yy) / (6 * scale)) % 2, band = (int)(xx / (60 * scale)) % 3;
                        px[yy * w + xx] = band switch { 0 => k == 0 ? 0xA9B4C2u : 0xC9D1DBu, 1 => k == 0 ? 0xB7C4A9u : 0xD3DCC6u, _ => k == 0 ? 0xC2B0A9u : 0xDDCEC7u };
                    }
                Fill(460, 190, 236, 110, Dark);                                              // 深色卡片
                for (int yy = S(320); yy < h; yy++)                                          // 底部渐变条
                    for (int xx = 0; xx < w; xx++)
                    {
                        double t = xx / (double)w;
                        uint r = (uint)(0x58 + (0xC2 - 0x58) * t), g = (uint)(0x74 + (0x60 - 0x74) * t), b = (uint)(0xC9 + (0x7A - 0xC9) * t);
                        px[yy * w + xx] = r << 16 | g << 8 | b;
                    }
                Fill(484, 366, 96, 36, White); Fill(600, 366, 96, 36, Blue);                 // 取消 / 导出
                var raw = MemoryMarshal.AsBytes(px.AsSpan()).ToArray();
                Marshal.Copy(raw, 0, bits, raw.Length);
            }

            SetBkMode(dc, 1);
            void Text(string text, double x, double y, double size, uint rgb, bool bold = false)
            {
                nint font = CreateFontW(-(int)Math.Round(size * scale), 0, 0, 0, bold ? 600 : 400, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
                nint was = SelectObject(dc, font);
                SetTextColor(dc, (rgb >> 16 & 0xFF) | (rgb & 0xFF00) | (rgb & 0xFF) << 16);
                TextOutW(dc, (int)Math.Round(x * scale), (int)Math.Round(y * scale), text, text.Length);
                SelectObject(dc, was);
                DeleteObject(font);
            }
            // 不翻译：演示数据
            Text("Export settings", 24, 16, 22, Ink, true);
            Text("Choose where exported files are saved and how", 24, 58, 14, Muted);
            Text("existing files with the same name are handled.", 24, 78, 14, Muted);
            Text("Destination folder", 24, 116, 14, Ink);
            Text("Ext.", 640, 116, 14, Muted);
            Text(@"D:\Exports\2026", 36, 146, 14, Ink);
            Text("Browse…", 488, 146, 14, White);
            Text("Overwrite existing files without asking", 50, 190, 14, Ink);
            Text("Preview is not available for RAW images", 40, 250, 15, 0x1B1B1B, true);
            Text("Last export", 478, 204, 13, DarkMuted);
            Text("2 minutes ago · 14 files", 478, 228, 15, DarkInk);
            Text("Tip: press Ctrl+E to repeat the last export", 24, 334, 15, White);
            Text("Cancel", 508, 374, 14, Ink);
            Text("Export", 627, 374, 14, White, true);

            var bytes = new byte[w * h * 4];
            Marshal.Copy(bits, bytes, 0, bytes.Length);
            for (int i = 3; i < bytes.Length; i += 4) bytes[i] = 0xFF;   // GDI 不写 alpha
            return new ScreenshotImage(w, h, bytes);
        }
        finally
        {
            SelectObject(dc, old);
            DeleteObject(dib);
            DeleteDC(dc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BitmapInfo { public int Size, Width, Height; public short Planes, BitCount; public int Compression, SizeImage, XPels, YPels, ClrUsed, ClrImportant, Colors; }
    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] static extern nint CreateFontW(int height, int width, int escapement, int orientation, int weight, uint italic, uint underline, uint strike, uint charset, uint outPrecision, uint clipPrecision, uint quality, uint pitch, string face);
    [DllImport("gdi32.dll")] static extern uint SetTextColor(nint dc, uint color);
    [DllImport("gdi32.dll")] static extern int SetBkMode(nint dc, int mode);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] static extern bool TextOutW(nint dc, int x, int y, string text, int length);
}
