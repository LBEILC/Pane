using System.Text;
using System.Text.Json.Nodes;
using Pane.Contracts;
using Pane.Services.Clipboard;
using Pane.Services.Cloud;
using Pane.Services.Memo;
using Pane.Settings;

internal static partial class Program
{
    // 标准输入只接收夹具的阶段名。所有状态均来自运行中的 Windows 服务。
    static async Task MobilePeer(ushort port, string root, string pictures, string kind)
    {
        if (port == 0 || Directory.Exists(root) || kind is not ("web" or "ios")) throw new ArgumentException("需要新建的测试目录和本机端口");
        Environment.SetEnvironmentVariable("PANE_CLOUD_BASE", $"http://127.0.0.1:{port}/api/v1");
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = timeout.Token;
        var pc = new SettingsStore(root, Defaults());
        pc.Load();
        pc.Save(pc.Current with { Modules = new() { ["cloud"] = true } });
        var source = new ClipFixture();
        var writer = new MobileWriter();
        using var history = new ClipboardHistory(pc, source, writer, new WindowsClipboardImages());
        var notes = new NoteStore(() => Pane.Services.Clipboard.StorageLocation.ResolveMemo(root,pc.Current.Storage).Path, pc.StorageSync, File.Delete);
        await Task.WhenAll(history.Ready, notes.Completion);
        var network = new Faults();
        await using var account = new AccountService(root, "1.0.0", network);
        string email = kind + "@example.test";
        Check((await account.SendCodeAsync(email, CodePurpose.Register, ct)).Ok, "注册发码");
        Console.WriteLine("CODE");
        string code = (await Console.In.ReadLineAsync(ct))!;
        var registered = await account.RegisterAsync(email, code, "Pane-fixture-601", "Fixture", new("2026-11-23","2026-11-23",true), ct);
        Check(registered.Ok, "注册 " + registered.Error);
        Check((await account.RenameDeviceAsync(account.DeviceId, "Fixture PC", ct)).Ok, "电脑命名");
        Console.WriteLine("GRANT");
        if (await Console.In.ReadLineAsync(ct) != "granted") throw new InvalidDataException("缺少套餐");
        Check((await account.RefreshAsync(ct)).Ok, "刷新账号");
        await using var sync = new SyncService(pc, account, notes: notes);
        string name = "Fixture " + kind;
        string? noteId = null;
        Task Wait(Func<bool> condition, string label) => Until(() => Task.FromResult(condition()), label, () => sync.State + "/" + sync.ErrorCode);
        ClipEntry? Sent() => history.Snapshot().FirstOrDefault(e => e.Text is "mobile text" or "edited text");
        Note? MobileNote() => notes.All.FirstOrDefault(n => n.Text == "mobile note");
        async Task Tags(string? clip, string? note, int? color)
        {
            await Wait(() => history.Tags().SequenceEqual(clip == null ? [] : new ClipTag[] { new(clip,color) }) &&
                notes.Tags.SequenceEqual(note == null ? [] : new NoteTag[] { new(note,color) }), "两套标签定义和色点");
            await Wait(() => Sent() is { Pinned:true } entry && entry.Tags.SequenceEqual(clip == null ? [] : new[] { clip }) &&
                MobileNote() is {} memo && memo.Tags.SequenceEqual(note == null ? [] : new[] { note }), "条目引用和内容");
        }
        Console.WriteLine("READY");
        while (await Console.In.ReadLineAsync(ct) is {} line)
        {
            var req = JsonNode.Parse(line)!;
            var result = new JsonObject();
            string action = (string)req["action"]!;
            switch (action)
            {
                case "start":
                    await sync.ApplyAsync(new(Enabled:true, Settings:false, Usage:false, Clipboard:true, Notes:true),ct);
                    await Ready(sync);
                    var devices = (await account.GetDevicesAsync(ct)).Value!;
                    Check(devices.Single(d => d.Name == name).Kind.ToString().Equals(kind,StringComparison.OrdinalIgnoreCase), "真实设备类型");
                    break;
                case "seed":
                    result["at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    if (kind == "web") history.CloudLink.Time = new FixedTime(DateTimeOffset.UtcNow.AddSeconds(3));
                    source.Copy(new(Text:"desktop text", Source:"fixture"));
                    source.Copy(new(Png:File.ReadAllBytes(Path.Combine(pictures,"colors.png")), Source:"fixture"));
                    history.CloudLink.Time = TimeProvider.System;
                    noteId = notes.Add("desktop note").Id;
                    await Wait(() => history.Snapshot().Any(e => e.Kind == ClipKind.Image), "电脑捕获图片");
                    var image = history.Snapshot().Single(e => e.Kind == ClipKind.Image);
                    result["original"] = Convert.ToBase64String(File.ReadAllBytes(image.ContentPath!));
                    result["thumb"] = Convert.ToBase64String(ClipboardThumbnail.Read(image.Thumbnail!.Path!));
                    result["note"] = noteId;
                    break;
                case "duplicate":
                    Check(history.Snapshot().Count(e => e.Text == "desktop text") == 1, "同文只有一条");
                    break;
                case "text":
                    await Wait(() => history.Snapshot().FirstOrDefault() is {Text:"mobile text"} e && e.SourceDevice == name, "文字在首位，来源设备名称");
                    break;
                case "image":
                    await Wait(() => history.Snapshot().FirstOrDefault() is {Kind:ClipKind.Image} e && e.SourceDevice == name, "图片在首位，来源设备名称");
                    var incoming = history.Snapshot().First();
                    await history.PasteAsync(Sent()!.Id,false,0,ct);
                    Check(writer.Last?.Text == "mobile text", "隔离粘贴文字");
                    Check((await sync.FetchOriginalAsync(incoming.Id,ct)).Ok, "下载手机原图");
                    await history.PasteAsync(incoming.Id,false,0,ct);
                    Check(File.ReadAllBytes(writer.Last!.ContentPath!).SequenceEqual(Convert.FromBase64String((string)req["original"]!)), "隔离粘贴原图逐字节");
                    break;
                case "created": await Tags("clip one","note one",2); break;
                case "renamed": await Tags("clip two","note two",2); break;
                case "colored": await Tags("clip two","note two",5); break;
                case "untagged": await Tags(null,null,null); break;
                case "edited":
                    await Wait(() => Sent()?.Text == "edited text" && notes.Find(noteId!)?.Text == "mobile edit", "电脑收到两种正文修改");
                    break;
                case "offline":
                    network.Fail = true;
                    notes.Update(noteId!, "desktop fork");
                    await notes.Completion;
                    break;
                case "conflict":
                    network.Fail = false;
                    await sync.SyncNowAsync(ct);
                    break;
                case "merged":
                    await Wait(() => notes.All.Count(n => n.Text is "desktop fork" or "mobile fork") == 2, "电脑保留冲突双份");
                    result["desktopFrom"] = notes.All.Single(n=>n.Text=="desktop fork").From;
                    result["mobileFrom"] = notes.All.Single(n=>n.Text=="mobile fork").From;
                    break;
                case "deleted":
                    await Wait(() => Sent() == null && MobileNote() != null, "删除剪贴板后备忘录仍在");
                    break;
                case "filtered":
                    string id = SyncCrypto.Id(account.DataKey,"settings","General.PanelRadius");
                    var body = SyncCrypto.Encrypt(account.DataKey,"settings",id,"{\"v\":1,\"k\":\"General.PanelRadius\",\"val\":24,\"at\":1}");
                    var reply = await account.SyncRequest("sync",new(){["cursor"]=0, ["changes"]=new JsonArray(new JsonObject
                        { ["c"]="settings", ["id"]=id, ["base"]=0, ["data"]=body })},account.SyncToken!,ct);
                    Check(reply["accepted"]!.AsArray().Count == 1, "服务端接收手机过滤类别");
                    result["seq"] = reply["seq"]!.DeepClone();
                    await sync.SyncNowAsync(ct);
                    var journal = JsonNode.Parse(File.ReadAllBytes(new SyncJournalFiles(root).PathFor(SyncBackendKind.Cloud,account.SyncIdentity().Owner!)))!;
                    Check((long)journal["Cursor"]! >= (long)result["seq"]!, "Windows 游标越过该序号");
                    break;
                case "clear":
                    history.ClearUnpinned();
                    await sync.SyncNowAsync(ct);
                    break;
                case "quit": Console.WriteLine(new JsonObject { ["checks"]=checks }.ToJsonString()); return;
                default: throw new InvalidDataException("未知测试阶段");
            }
            Console.WriteLine(result.ToJsonString());
        }
    }
}
