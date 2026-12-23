// 界面开发用的剪贴板假数据，照原型 prototype/data.js 的 clips。不读写真实剪贴板。
using Pane.Contracts;

namespace Pane.DesignData;

public sealed class ClipboardSample : IClipboardHistory
{
    static readonly Dictionary<string, LauncherIcon> Sources = new()
    {
        ["Edge"] = new("globe", null, "#4fd1c5", "#1673c9"),
        ["微信"] = new("chat", null, "#3ddc84", "#13a85a"),
        ["终端"] = new("terminal", null, "#4a4f5c", "#1e2128"),
        ["截图工具"] = new("scissors", null, "#b993ff", "#7b4fe0"),
        ["文件资源管理器"] = new("folder", null, "#ffd36b", "#f0a020"),
        ["Photoshop"] = new("image", null, "#3ec1ff", "#0b3a66"),
        ["记事本"] = new("note", null, "#7cc4ff", "#3d8bdb"),
        ["Visual Studio Code"] = new("code", null, "#3fa9f5", "#1769c4"),
    };

    readonly List<ClipEntry> entries;

    /// <summary>最近建的一份（演示的文件传输 FileTransferSample 改这里的条目状态）。</summary>
    internal static ClipboardSample? Current { get; private set; }

    public ClipboardSample()
    {
        Current = this;
        var now = DateTimeOffset.Now;
        int id = 0;
        ClipEntry T(ClipKind kind, string text, string source, int ago, bool pinned = false) =>
            new((id++).ToString(), kind, text, null, null, null, null, source, Sources.GetValueOrDefault(source), now.AddMinutes(-ago), pinned);
        ClipEntry I(string text, int w, int h, string from, string to, string source, int ago) =>
            new((id++).ToString(), ClipKind.Image, text, null, new ClipPicture(null, from, to), w, h, source, Sources.GetValueOrDefault(source), now.AddMinutes(-ago), false);

        entries =
        [
            T(ClipKind.Text, "pane@example.com", "Edge", 9000, pinned: true) with { Tags = ["常用"] },
            T(ClipKind.Text, "上海市徐汇区漕溪北路 88 号 6 楼 前台转设计组", "微信", 20000, pinned: true) with { Tags = ["常用", "地址"] },
            T(ClipKind.Code, "dotnet publish src/Pane.App -c Release -r win-x64", "终端", 3000, pinned: true),
            T(ClipKind.Text, "您好，文件已收到，我们核对后今天下班前回复您。", "微信", 12000, pinned: true) with { Tags = ["回复模板"] },
            T(ClipKind.Color, "#5874C9", "Photoshop", 26000, pinned: true),
            T(ClipKind.Text, "发票抬头：示例科技有限公司　税号 91310000XXXXXXXX0X", "记事本", 40000, pinned: true) with { Tags = ["常用", "工作", "发票"] },
            T(ClipKind.Link, "https://github.com/example/pane/issues", "Edge", 50000, pinned: true),
            T(ClipKind.Code, "git commit -m \"[设计] 网页风格原型\" -- prototype/index.html", "终端", 2),
            I("截图", 1280, 720, "#f8b195", "#6c5b7b", "截图工具", 6),
            T(ClipKind.Link, "https://learn.microsoft.com/windows/apps/winui/winui3/", "Edge", 14),
            T(ClipKind.Text, "| 项目 | 预算 | 负责人 |\n| --- | --- | --- |\n| 官网改版 | 12 万 | 设计组 |", "Edge", 22) with { Rich = true, Tags = ["工作"] },
            T(ClipKind.Text, "会议改到周四下午三点，地点不变，记得带上打印好的方案和预算表。", "微信", 31) with { Tags = ["工作"] },
            T(ClipKind.Text, @"D:\设计", "资源管理器", 3600),   // 网址和路径（141）：文字是文件夹路径
            new((id++).ToString(), ClipKind.Files, null, [@"D:\设计\设计稿-v3.fig", @"D:\设计\图标导出.zip", @"D:\设计\说明.txt"], null, null, null,
                "文件资源管理器", Sources["文件资源管理器"], now.AddMinutes(-48), false),
            T(ClipKind.Color, "#3B82F6", "Photoshop", 65),
            T(ClipKind.Text, "磨砂玻璃的层次自下而上是：背后内容模糊、亮度层、着色层、噪点，最后是一圈细微的高光边框。", "记事本", 120) with { Rich = true },
            I("照片", 4032, 3024, "#a1c4fd", "#1b4332", "微信", 190),
            T(ClipKind.Code, "SetWindowCompositionAttribute(hwnd, ref data);", "Visual Studio Code", 260),
            T(ClipKind.Text, "快递单号 SF1402 8873 6650", "微信", 1600),
            T(ClipKind.Link, "https://www.example.com/blog/acrylic-material-deep-dive", "Edge", 2900),
            T(ClipKind.Text, "WiFi：Pane-Studio-5G", "记事本", 4300),
            I("截图", 1280, 720, "#f8b195", "#6c5b7b", "截图工具", 12000) with { Original = ClipOriginal.Expired, SourceDevice = "笔记本" },
            I("照片", 4032, 3024, "#a1c4fd", "#1b4332", "微信", 4800) with { Original = ClipOriginal.NotSynced, SourceDevice = "笔记本" },
        ];
        // 截图核对用（Pane 云）：设了 PANE_DESIGN_SYNC 时，最上面多几条另一台电脑「笔记本」刚同步来的，含正在下载原图的图片
        if (Environment.GetEnvironmentVariable("PANE_DESIGN_SYNC") is { Length: > 0 } and not "off")
            entries.InsertRange(7,
            [
                T(ClipKind.Text, "周五的评审改到 10 点，会议室 B", "微信", 1) with { SourceDevice = "笔记本" },
                I("截图", 1920, 1080, "#43cea2", "#185a9d", "截图工具", 3) with { SourceDevice = "笔记本", Original = ClipOriginal.Downloading },
                I("照片", 4000, 3000, "#f6d365", "#fda085", "微信", 5) with { SourceDevice = "笔记本", Original = ClipOriginal.NotSynced },
            ]);
        // 截图核对用（187 剪贴板文件）：同样设了 PANE_DESIGN_SYNC 时，再插几条别的电脑复制的文件，覆盖各种传输状态
        //（可局域网直传 / 多文件组逐项进度 / 超过 20 MB 且局域网没有源设备 / 经 Pane 云中转 / 云端暂存过期）。点「立即获取」由 FileTransferSample 模拟进度
        if (Environment.GetEnvironmentVariable("PANE_DESIGN_SYNC") is { Length: > 0 } and not "off")
            entries.InsertRange(7, FileSamples(now, ref id));
        // 截图核对用（PANE-99 密钥库）：设了 PANE_DESIGN_AGENT 时，最上面多两条带敏感识别结果的条目（一段 .env 含 3 个假 key、一个单独的假 key），
        // 剪贴板操作列表里出现「存入密钥库」，设置页的存入表单从这里取片段
        if (Environment.GetEnvironmentVariable("PANE_DESIGN_AGENT") is { Length: > 0 })
            entries.InsertRange(7, AgentSamples(now, ref id));
        // 截图核对用（issue 135）：设了 PANE_DESIGN_JSON 时最上面多一条像 JSON 的文字，行尾按钮和 Ctrl+B 是「JSON 工具」
        if (Environment.GetEnvironmentVariable("PANE_DESIGN_JSON") is { Length: > 0 })
            entries.Insert(7, new((id++).ToString(), ClipKind.Text, "{\"code\":0,\"message\":\"\\u8bf7\\u6c42\\u6210\\u529f\",\"data\":{\"order_id\":20261223000000017,\"amount\":128.50}}", null, null, null, null, "Microsoft Edge", null, now, false));
        // 截图核对用：PANE_DESIGN_CLIP_PINS=N 只保留前 N 条固定（看没有固定、固定很少时的已固定区；默认 7 条）
        if (int.TryParse(Environment.GetEnvironmentVariable("PANE_DESIGN_CLIP_PINS"), out var keepPins))
            for (var i = 0; i < entries.Count; i++)
                if (entries[i].Pinned && keepPins-- <= 0) entries[i] = entries[i] with { Pinned = false };
        // 截图核对用：PANE_DESIGN_CLIP_IMAGES=「缩略图路径|原图宽|原图高;…」时，再插几条用真实位图的图片条目（固定在最前，看各种比例的排版）
        var real = Environment.GetEnvironmentVariable("PANE_DESIGN_CLIP_IMAGES");
        if (!string.IsNullOrEmpty(real))
        {
            int ago = 0;
            foreach (var item in real.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var p = item.Split('|');
                entries.Add(new((id++).ToString(), ClipKind.Image, null, null, new ClipPicture(p[0]), int.Parse(p[1]), int.Parse(p[2]),
                    "截图工具", Sources["截图工具"], now.AddMinutes(-ago++), true, ContentPath: p[0]));   // 固定，排在最前面；完整图片就用这张（识别图片 162 要）
            }
        }
    }

    public event EventHandler? Changed;

    // ---- 187：别的电脑来的文件条目（假数据；文件名、大小、摘要都是编的） ----
    const long KB = 1024, MB = 1024 * 1024;
    static int fileSeq;
    static ClipFileItem F(string name, long length, ClipFileState state = ClipFileState.Remote, ClipFileRoute route = ClipFileRoute.Lan,
        long verified = 0, string? error = null)
    {
        var n = (++fileSeq).ToString("D2");
        return new($"f{n}AAAAAAAAAAAAAAAAAAA", $"v{n}AAAAAAAAAAAAAAAAAAA", name, length, new string('A', 62) + n)
        {
            State = state, Route = route, VerifiedBytes = state == ClipFileState.Ready ? length : verified, Error = error,
            LocalPath = state == ClipFileState.Ready ? $@"C:\Users\你\AppData\Local\Pane\Received\{name}" : null,
        };
    }
    static ClipEntry RemoteFiles(string id, IReadOnlyList<ClipFileItem> items, DateTimeOffset copied, string device = "笔记本") =>
        new(id, ClipKind.Files, null, ReadyPaths(items), null, null, null, "文件资源管理器", Sources["文件资源管理器"], copied, false)
        { SourceDevice = device, FileItems = items };
    static List<string> ReadyPaths(IReadOnlyList<ClipFileItem> items) =>
        items.Where(i => i.State == ClipFileState.Ready && i.LocalPath != null).Select(i => i.LocalPath!).ToList();

    static List<ClipEntry> FileSamples(DateTimeOffset now, ref int id) =>
    [
        // 单个文件，同一局域网能直传：粘贴时获取
        RemoteFiles((id++).ToString(), [F("报价单-2026.xlsx", 2 * MB + 420 * KB)], now.AddMinutes(-2)),
        // 多文件组：第一项已收到、第二项正在接收、第三项排队（可先粘贴已完成的）
        RemoteFiles((id++).ToString(), [F("方案说明.docx", 860 * KB, ClipFileState.Ready), F("界面截图.zip", 96 * MB, ClipFileState.Transferring, verified: 44 * MB),
            F("预算表.xlsx", 310 * KB, ClipFileState.Queued)], now.AddMinutes(-4)),
        // 超过 20 MB，局域网里没有源设备：不走云中转
        RemoteFiles((id++).ToString(), [F("演示录屏.mp4", 1638 * MB, route: ClipFileRoute.None, error: "lan_only")], now.AddMinutes(-26)),
        // 20 MB 以内，局域网连不上：经 Pane 云中转
        RemoteFiles((id++).ToString(), [F("合同扫描件.pdf", 8 * MB + 300 * KB, route: ClipFileRoute.Relay)], now.AddMinutes(-35), "书房台式机"),
        // 云端暂存已过期、源设备也不在线
        RemoteFiles((id++).ToString(), [F("发票.pdf", 420 * KB, route: ClipFileRoute.None, error: "relay_expired")], now.AddDays(-8), "书房台式机"),
    ];

    /// <summary>演示的文件传输改一项的状态，同时更新条目的 Files（只放已完成的本机路径）。</summary>
    internal void UpdateFile(string clipId, string fileId, Func<ClipFileItem, ClipFileItem> change, bool notify = true)
    {
        var i = entries.FindIndex(e => e.Id == clipId);
        if (i < 0 || entries[i].FileItems is not { } items) return;
        var next = items.Select(f => f.FileId == fileId ? change(f) : f).ToList();
        entries[i] = entries[i] with { FileItems = next, Files = ReadyPaths(next) };
        if (notify) Changed?.Invoke(this, EventArgs.Empty);
    }

    // 假 key 和识别结果（任务 200 第六节的样子）：片段的位置按正文现算，hint 照 6.5 写好
    static ClipEntry[] AgentSamples(DateTimeOffset now, ref int id)
    {
        const string env = "OPENAI_API_KEY=sk-proj-DEMO1111fakeKEYforPaneUIonly1111cd34\nANTHROPIC_API_KEY=sk-ant-api03-DEMO2222fakeKEYforPaneUI2222ef56\nDATABASE_URL=postgres://demo:demo-pass@db.example.com:5432/app";
        SensitivePart Part(int index, string kind, string hint, string label, string value) => new(index, kind, hint, label, env.IndexOf(value, StringComparison.Ordinal), value.Length);
        var parts = new[]
        {
            Part(1, "openai", "sk-p…cd34", "OPENAI_API_KEY", "sk-proj-DEMO1111fakeKEYforPaneUIonly1111cd34"),
            Part(2, "anthropic", "sk-a…ef56", "ANTHROPIC_API_KEY", "sk-ant-api03-DEMO2222fakeKEYforPaneUI2222ef56"),
            Part(3, "connection_string", "postgres://db.example.com/…/app", "DATABASE_URL", "postgres://demo:demo-pass@db.example.com:5432/app"),
        };
        const string single = "sk-proj-DEMO3333fakeKEYforPaneUIonly3333gh78";
        var one = new SensitivePart(1, "openai", "sk-p…gh78", null, 0, single.Length);
        return
        [
            // PANE-98：用户手动标为敏感的一条（没有片段，hint 是 ••••）；操作列表里有「取消敏感」「恢复自动识别」
            new((id++).ToString(), ClipKind.Text, "测试环境 VPN 口令 demo-vpn-0000-fake", null, null, null, null, "微信", Sources["微信"], now.AddMinutes(-9), false)
            { Sensitivity = new(true, "manual", "••••", [SensitiveReason.Manual], [], true, 1) },
            new((id++).ToString(), ClipKind.Code, env, null, null, null, null, "Visual Studio Code", Sources["Visual Studio Code"], now.AddMinutes(-4), false)
            { Sensitivity = new(true, "openai", "sk-p…cd34", [SensitiveReason.KnownPrefix], parts, null, 1) },
            new((id++).ToString(), ClipKind.Text, single, null, null, null, null, "Edge", Sources["Edge"], now.AddMinutes(-1), false)
            { Sensitivity = new(true, "openai", "sk-p…gh78", [SensitiveReason.KnownPrefix], [one], null, 1) },
        ];
    }

    internal ClipEntry? Find(string clipId) => entries.Find(e => e.Id == clipId);

    // 手动标记（PANE-98）：演示里不跑识别，只按任务 200 6.1 改结论——true 标为敏感，false 取消（之后不再自动标回），null 恢复到原来的识别结果
    readonly Dictionary<string, ClipSensitivity?> autoSensitivity = [];
    public void SetSensitive(string id, bool? sensitive)
    {
        int i = entries.FindIndex(e => e.Id == id);
        if (i < 0) return;
        var e = entries[i];
        if (!autoSensitivity.ContainsKey(id)) autoSensitivity[id] = e.Sensitivity is { Manual: null } auto ? auto : null;
        var was = autoSensitivity[id];
        entries[i] = e with
        {
            Sensitivity = sensitive switch
            {
                true => (was ?? new(true, "manual", "••••", [], [], null, 1)) with { Sensitive = true, Manual = true, Reasons = [.. was?.Reasons ?? [], SensitiveReason.Manual] },
                false => (was ?? new(false, "manual", "••••", [], [], null, 1)) with { Sensitive = false, Manual = false },
                null => was,
            },
        };
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<ClipEntry> Snapshot() =>
        entries.OrderByDescending(e => e.Pinned).ThenByDescending(e => e.CopiedAt).ToList();

    public Task PasteAsync(string id, bool plainText, nint targetWindow, CancellationToken cancellationToken)
    {
        // 假数据：粘贴后挪到最前（已固定的保持原位），不碰真实剪贴板
        var i = entries.FindIndex(e => e.Id == id);
        if (i >= 0 && !entries[i].Pinned) { entries[i] = entries[i] with { CopiedAt = DateTimeOffset.Now }; Changed?.Invoke(this, EventArgs.Empty); }
        return Task.CompletedTask;
    }

    // 假数据：只复制（PANE-55）同粘贴，挪到最前，不碰真实剪贴板。PANE_DESIGN_CLIP_COPY=unsupported 演示服务还没实现时的降级提示
    public Task CopyAsync(string id, CancellationToken cancellationToken) =>
        Environment.GetEnvironmentVariable("PANE_DESIGN_CLIP_COPY") == "unsupported" ? throw new NotSupportedException() : PasteAsync(id, false, 0, cancellationToken);

    // 假数据：拖出（PANE-115）只交文字，图片、文件没有真实路径
    public Task<ClipDragContent> DragContentAsync(string id, CancellationToken cancellationToken) =>
        entries.Find(e => e.Id == id) is { Text: { } text, Kind: not ClipKind.Image }
            ? Task.FromResult(new ClipDragContent(text, null, null, []))
            : Task.FromException<ClipDragContent>(new FileNotFoundException());

    public void MarkDropped(string id) => _ = PasteAsync(id, false, 0, CancellationToken.None);

    public void SetPinned(string id, bool pinned)
    {
        var i = entries.FindIndex(e => e.Id == id);
        if (i < 0) return;
        entries[i] = entries[i] with { Pinned = pinned };
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Delete(string id)
    {
        if (entries.RemoveAll(e => e.Id == id) > 0) Changed?.Invoke(this, EventArgs.Empty);
    }

    public void ClearUnpinned()
    {
        if (entries.RemoveAll(e => !e.Pinned && e.Tags.Count == 0) > 0) Changed?.Invoke(this, EventArgs.Empty);
    }

    // ---- 2026-11-23（106）：标签、编辑、粘贴方式（假数据：只改内存，不碰真实剪贴板） ----
    readonly List<ClipTag> tags = [new("常用", 1), new("工作", 4), new("回复模板", 2), new("地址", null), new("发票", 5)];

    public IReadOnlyList<ClipTag> Tags() => tags.ToList();

    public void SetTags(string id, IReadOnlyList<string> names)
    {
        var i = entries.FindIndex(e => e.Id == id);
        if (i < 0) return;
        var list = new List<string>();
        foreach (var raw in names)
        {
            var name = raw.Trim();
            if (name.Length == 0) continue;
            var def = tags.Find(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
            if (def is null) { def = new ClipTag(name, null); tags.Add(def); }
            if (!list.Contains(def.Name, StringComparer.OrdinalIgnoreCase)) list.Add(def.Name);
        }
        entries[i] = entries[i] with { Tags = list };
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateTag(string name, string newName, int? color)
    {
        var i = tags.FindIndex(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        if (i < 0) return;
        newName = newName.Trim();
        if (newName.Length == 0) newName = tags[i].Name;
        if (tags.Any(t => t != tags[i] && string.Equals(t.Name, newName, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException(newName);
        var old = tags[i].Name;
        tags[i] = new ClipTag(newName, color);
        for (var k = 0; k < entries.Count; k++)
            if (entries[k].Tags.Contains(old)) entries[k] = entries[k] with { Tags = entries[k].Tags.Select(t => t == old ? newName : t).ToList() };
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void DeleteTag(string name)
    {
        tags.RemoveAll(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        for (var k = 0; k < entries.Count; k++)
            if (entries[k].Tags.Contains(name)) entries[k] = entries[k] with { Tags = entries[k].Tags.Where(t => t != name).ToList() };
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public ClipTag CreateTag(string name, int? color)
    {
        name = name.Trim();
        if (name.Length == 0 || color is < 1 or > 6) throw new ArgumentException(Pane.Localization.Strings.Settings_Clipboard_TagInvalid);
        if (tags.Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException(Pane.Localization.Strings.Settings_Clipboard_TagRenameFailed);
        var tag = new ClipTag(name, color);
        tags.Add(tag);
        Changed?.Invoke(this, EventArgs.Empty);
        return tag;
    }

    public void UpdateText(string id, string text)
    {
        var i = entries.FindIndex(e => e.Id == id);
        if (i < 0 || string.IsNullOrEmpty(text)) return;
        entries[i] = entries[i] with { Text = text, Rich = false };
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public Task PasteAsAsync(string id, ClipPasteAs kind, nint targetWindow, CancellationToken cancellationToken) => PasteAsync(id, false, targetWindow, cancellationToken);
}
