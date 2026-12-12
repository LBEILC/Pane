using System.Text.Json.Nodes;
using Pane.Services.Clipboard;

namespace Pane.Services.Cloud;

// 直接运行产品的接收、清空、捕获和 Unknown 分支；关闭新版清单解码以回放已发布的 v1 行为。
internal sealed partial class SyncService
{
    internal async Task ReplayLegacy(JsonObject sequence, byte[] key, string fileId, string textId, ClipboardHistory history)
    {
        var journal = new SyncJournal();
        var clip = new ClipboardCategory(this, "clip", false);
        var control = new ClipboardCategory(this, "control", false);
        foreach (var step in sequence["steps"]!.AsArray())
        {
            var wire = step!["wire"]!.AsObject();
            await ((string?)wire["c"] == "control" ? control : clip).Receive(journal, wire, key, false, default);
            clip.Capture(journal, key, "local");
            var entries = history.Snapshot();
            if (entries.Count != step["visible"]!.AsArray().Count || entries.Any(e => e.Text != "sample") ||
                !JsonNode.DeepEquals(journal.Records.GetValueOrDefault(fileId)?.Unknown, step["unknown"]) ||
                journal.Records.Values.Any(r => r.Dirty) || history.CloudSnapshot("owner","clip").Ledger.Deleted.ContainsKey(fileId))
                throw new InvalidDataException("旧端回放第 " + wire["seq"] + " 步");
        }
        // 旧端主动清空时，只有 control 需要提交；Unknown 的外层密文逐字保留。
        store.Update(s => s with { SyncOptions = s.SyncOptions with { Enabled = true, Clipboard = true } });
        history.CloudLink.Owner = () => "owner";
        history.Capture(new(Text: "local-clear", Source: "sample"));
        if (history.Snapshot().Count != 1) throw new InvalidDataException("旧端主动清空的已知条目");
        string original = journal.Records[fileId].Unknown!.ToJsonString();
        history.ClearUnpinned();
        control.Capture(journal, key, "local");
        clip.Capture(journal, key, "local");
        if (history.Snapshot().Count != 0 || journal.Records[fileId].Unknown?.ToJsonString() != original ||
            journal.Records.Values.Where(r => r.Dirty).Select(r => r.Category).Single() != "control" ||
            history.CloudSnapshot("owner", "clip").Ledger.Deleted.ContainsKey(fileId))
            throw new InvalidDataException("旧端主动清空改写了未知记录");
    }
}
