using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Pane.Contracts;
using Pane.Services.Ai;
using Pane.Services.Clipboard;
using Pane.Services.Cloud;
using Pane.Settings;

internal static partial class Program
{
    /// <summary>
    /// 验证任务 200 6.6 / 6.8 / 11.5 的同步边界：
    /// 1. AgentSettings 不同步、不被远端覆盖；
    /// 2. 剪贴板同步记录格式不变（通过真实 ClipboardCategory.Capture 生成 SyncRecord，断言 Body 字段集合完全不变）；
    /// 3. 远端到达的含假 key 条目在本机按内容规则识别，仅更新 Pinned/Tags 时保留本机敏感结果与窗口标题。
    /// </summary>
    static async Task SensitiveSync200Tests()
    {
        int before = checks;
        var root = Directory.CreateTempSubdirectory("Pane-200-sync-");
        try
        {
            // 1. AgentSettings 本机专属：Leaves 不上传，Apply 忽略远端补丁
            var localSettings = Defaults() with { Agent = new AgentSettings(EntropyDetection: false) };
            var leaves = SyncData.Leaves(localSettings);
            Check(!leaves.Any(p => p.Key == "Agent" || p.Key.StartsWith("Agent.", StringComparison.Ordinal)),
                "AgentSettings 不进同步叶子集");

            var patched = SyncData.Apply(localSettings, new JsonObject
            {
                ["Agent"] = new JsonObject { ["EntropyDetection"] = true },
                ["Agent.EntropyDetection"] = true
            });
            Check(!patched.Agent.EntropyDetection, "远端补丁不覆盖本机 AgentSettings");

            // 2. 剪贴板同步记录格式不变：构造带完整 Sensitivity + Markers + WindowTitle 的本机条目，经真实 ClipboardCategory.Capture 生成同步记录
            string dirA = Path.Combine(root.FullName, "devA");
            byte[] dataKey = RandomNumberGenerator.GetBytes(32);
            var secretStoreA = new SecretStore(Path.Combine(dirA, "cloud"));
            secretStoreA.Write("session.dpapi", new JsonObject
            {
                ["id"] = "owner-200",
                ["token"] = "tok-200",
                ["key"] = CloudKeys.Encode(dataKey),
                ["email"] = "demo@example.test"
            }.ToJsonString());

            var storeA = new SettingsStore(dirA, Defaults());
            storeA.Save(Defaults() with
            {
                Clipboard = Defaults().Clipboard with { HonorExcludeMarker = false },
                SyncOptions = new SyncOptions { Enabled = true, Clipboard = true, Backend = SyncBackendKind.Cloud }
            });
            var sourceA = new ClipFixture();
            using var historyA = new ClipboardHistory(storeA, sourceA, sourceA, new WindowsClipboardImages());
            await historyA.Ready;
            historyA.CloudLink.Owner = () => "owner-200";

            using var scannerA = new ClipboardSensitiveScanner(historyA, storeA, batchSize: 10, persistIntervalMs: 500, batchYieldMs: 0);
            scannerA.Start();
            await scannerA.WaitForIdleAsync();

            string fakeKey = "sk-proj-SyncWireTest1234567890ABCDEFGHIJKL";
            sourceA.Copy(new ClipboardContent(
                Text: fakeKey,
                Program: "msedge.exe",
                Source: "Microsoft Edge",
                Exclude: true,
                WindowTitle: "API keys - OpenAI Platform"));

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 3000)
            {
                if (historyA.Snapshot().Single().Sensitivity != null) break;
                await Task.Delay(25);
            }
            var entryA = historyA.Snapshot().Single();
            var storedA = historyA.Lookup(entryA.Id)!;
            Check(entryA.Sensitivity is { Sensitive: true, Kind: "openai" }
                && entryA.WindowTitle == "API keys - OpenAI Platform"
                && storedA.Markers == ClipSourceMarkers.ExcludeFromMonitor,
                "源设备本机条目具备 Sensitivity、WindowTitle、Markers");

            await using var accountA = new AccountService(dirA, "1", new Fake());
            await using var syncA = new SyncService(storeA, accountA);
            var catField = typeof(SyncService).GetField("categories", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var cats = (Dictionary<string, ISyncCategory>)catField.GetValue(syncA)!;
            var clipCategory = cats["clip"];

            var journal = new SyncJournal();
            clipCategory.Capture(journal, dataKey, "device-A");
            Check(journal.Records.Count == 1, "敏感条目照常生成剪贴板同步记录（6.8、第十三节 #1）");

            var wireBody = journal.Records.Values.Single().Body!;
            var expectedKeys = new HashSet<string>(StringComparer.Ordinal)
            {
                "v", "at", "kind", "origin", "source", "h", "copied", "width", "height", "text", "html", "rtf",
                "pinAt", "pinned", "tags", "tagsAt"
            };
            var actualKeys = wireBody.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
            Check(actualKeys.SetEquals(expectedKeys),
                $"剪贴板同步记录字段格式完全不变：actual=[{string.Join(',', actualKeys.OrderBy(x => x))}]");
            Check((string?)wireBody["text"] == fakeKey && (int?)wireBody["v"] == 1,
                "同步记录正文与版本号保持 v1 原样");
            Check(!actualKeys.Any(k => k.Contains("sensit", StringComparison.OrdinalIgnoreCase)
                || k.Contains("marker", StringComparison.OrdinalIgnoreCase)
                || k.Contains("window", StringComparison.OrdinalIgnoreCase)),
                "同步记录绝不含 sensitivity / markers / windowTitle");

            // 3. 接收端（devB）：远端到达的含假 key 条目在本机按内容规则识别（无来源标记、无窗口标题）
            var storeB = new SettingsStore(Path.Combine(root.FullName, "devB"), Defaults());
            storeB.Save(Defaults());
            var sourceB = new ClipFixture();
            using var historyB = new ClipboardHistory(storeB, sourceB, sourceB, new WindowsClipboardImages());
            await historyB.Ready;
            using var scannerB = new ClipboardSensitiveScanner(historyB, storeB, batchSize: 10, persistIntervalMs: 500, batchYieldMs: 0);
            scannerB.Start();
            await scannerB.WaitForIdleAsync();

            var remoteEntry = new ClipEntry("", ClipKind.Text, fakeKey, null, null, null, null, "Microsoft Edge", null, DateTimeOffset.UtcNow, false);
            var remoteReplica = new ClipReplica("owner-200", "cloud-rec-1", "device-A", ClipReplica.Now(), 0, 0, CopiedAt: remoteEntry.CopiedAt);
            var applied = historyB.CloudApply(remoteEntry, remoteReplica, null, "hash1", newRemote: true)!;
            Check(applied != null, "远端敏感条目到达本机");

            var evaluatedB = scannerB.EnsureEvaluated(applied!.Entry.Id)!;
            Check(evaluatedB.Sensitivity is { Sensitive: true, Kind: "openai" }
                && !evaluatedB.Sensitivity.Reasons.Contains(SensitiveReason.SourceMarker)
                && evaluatedB.WindowTitle == null,
                "6.6 远端条目在本机按内容规则识别（无来源标记、无窗口标题）");

            // 远端仅更新 Pinned / Tags（正文不变）：保留本机已有识别结果（含手动标记）
            historyB.SetSensitive(applied.Entry.Id, false);
            var pinnedUpdate = remoteEntry with { Pinned = true, Tags = ["work"] };
            var pinnedReplica = remoteReplica with { Pin = ClipReplica.Now(remoteReplica.Pin), Tags = ClipReplica.Now(remoteReplica.Tags) };
            historyB.CloudApply(pinnedUpdate, pinnedReplica, null, "hash1", newRemote: false);
            var afterPin = historyB.Snapshot().Single(e => e.Id == applied.Entry.Id);
            Check(afterPin.Pinned && afterPin.Tags.SequenceEqual(["work"])
                && afterPin.Sensitivity is { Sensitive: false, Manual: false },
                "远端更新 Pinned/Tags 且正文不变时保留本机 Sensitivity");

            Console.WriteLine($"PASS sensitive-sync-200 assertions={checks - before}");
        }
        finally
        {
            TestTemp.Delete(root.FullName, "Pane-200-sync-");
        }
    }
}
