using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Pane.Contracts;
using Pane.Services.Clipboard;
using Pane.Settings;

// 模拟旧版本不含新字段的索引记录，验证降级兼容性（任务 200 6.6、第十四节）。
internal sealed record LegacyClipEntryV2(
    string Id, ClipKind Kind, string? Text, string[]? Files, ClipPicture? Thumbnail,
    int? ImageWidth, int? ImageHeight, string Source, LauncherIcon? SourceIcon,
    DateTimeOffset CopiedAt, bool Pinned, string? ContentPath = null)
{
    public string[] Tags { get; init; } = [];
    public bool Rich { get; init; }
    public string? SourceDevice { get; init; }
    public ClipOriginal Original { get; init; } = ClipOriginal.Local;
}
internal sealed record LegacyStoredClipV2(LegacyClipEntryV2 Entry, string Fingerprint, string? FormatId = null);
internal sealed record LegacyClipboardIndexV2(int Version, ClipTag[] Tags, LegacyStoredClipV2[] Entries);
[JsonSerializable(typeof(LegacyClipboardIndexV2))]
internal partial class LegacyClipboardJson : JsonSerializerContext { }

static partial class Program
{
    [DllImport("kernel32.dll")]
    static extern uint SetErrorMode(uint mode);
    static void DisableWindowsCrashDialog() => SetErrorMode(0x0001 | 0x0002 | 0x8000);

    sealed record SampleCase(string Category, string Text, bool ExpectSensitive, string? ExpectKind = null, int? ExpectParts = null);

    static async Task Sensitive200Tests(bool includeBenchmark = false)
    {
        DisableWindowsCrashDialog();
        int before = checks;

        // 1. 样本集校准与正反例统计（6.2、6.3、6.4、12.4）
        RunSampleDatasetAndCalibration();

        // 2. hint 掩码逐项测试（6.5）
        TestSensitiveHints();

        // 3. 多片段、.env / YAML / JSON / export 标签、32 片段上限、词边界与 64 KiB 上限（6.1、6.3）
        TestPartsLabelsAndLimits();

        // 4. 来源标记与 HonorExcludeMarker 配合、窗口标题、手动标记 / 取消 / 重扫（6.1、6.6、12.2 #11）
        await TestSourceMarkersAndManualFlags();

        // 5. 存储兼容（旧索引读取、降级忽略新字段、旧设置读取、导出导入与 agent\ 排除）（6.6、6.8、11.5、12.2 #13）
        await TestStorageCompatibilityAndExportImport();

        // 6. 5000 条补扫、不卡面板、中断续扫、当场识别兜底（6.6、12.2 #12）
        await TestBackfill5000AndResume();

        // 7. 5 万条补扫性能与内存基准（12.4）
        if (includeBenchmark)
            await Benchmark50000Backfill();

        Console.WriteLine($"PASS sensitive200 assertions={checks - before};systemClipboard=0");
    }

    static List<SampleCase> BuildSampleDataset()
    {
        var rng = new Random(20261217);
        const string alphaNum = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        const string upperNum = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        const string urlSafe = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-";
        const string base64Chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        const string hexLower = "0123456789abcdef";
        const string hexMixed = "0123456789abcdefABCDEF";

        string Rand(string chars, int len)
        {
            var sb = new StringBuilder(len);
            for (int i = 0; i < len; i++) sb.Append(chars[rng.Next(chars.Length)]);
            return sb.ToString();
        }

        string RandMixedSecret(string chars, int len)
        {
            while (true)
            {
                string s = Rand(chars, len);
                bool u = false, l = false, d = false;
                foreach (char c in s)
                {
                    if (c is >= 'A' and <= 'Z') u = true;
                    else if (c is >= 'a' and <= 'z') l = true;
                    else if (c is >= '0' and <= '9') d = true;
                }
                if (u && l && d) return s;
            }
        }

        var list = new List<SampleCase>();

        // ---- 正例：覆盖 6.2 每种格式随机生成的假 key ----
        for (int i = 0; i < 20; i++)
        {
            list.Add(new("anthropic", $"sk-ant-api03-{Rand(urlSafe, 42 + i % 20)}", true, "anthropic"));
            string oaKind = (i % 3) switch { 0 => "proj", 1 => "svcacct", _ => "admin" };
            list.Add(new("openai", $"sk-{oaKind}-{Rand(urlSafe, 36 + i % 16)}", true, "openai"));
            list.Add(new("pane", $"sk-pane-{Rand(urlSafe, 24 + i % 12)}", true, "pane"));
            list.Add(new("sk", $"sk-{Rand(alphaNum, 32 + i % 16)}", true, "sk"));

            string ghPrefix = (i % 6) switch
            {
                0 => "ghp_", 1 => "gho_", 2 => "ghu_", 3 => "ghs_", 4 => "ghr_", _ => "github_pat_"
            };
            string ghVal = ghPrefix == "github_pat_"
                ? $"github_pat_{Rand(alphaNum, 22)}_{Rand(alphaNum, 59)}"
                : $"{ghPrefix}{Rand(alphaNum, 36)}";
            list.Add(new("github", ghVal, true, "github"));

            list.Add(new("gitlab", $"glpat-{Rand(urlSafe, 20 + i % 10)}", true, "gitlab"));
            list.Add(new("aws", $"{(i % 2 == 0 ? "AKIA" : "ASIA")}{Rand(upperNum, 16)}", true, "aws"));
            list.Add(new("google_api", $"AIza{Rand(urlSafe, 35)}", true, "google_api"));

            string slackPrefix = (i % 7) switch
            {
                0 => "xoxa-", 1 => "xoxb-", 2 => "xoxp-", 3 => "xoxo-", 4 => "xoxs-", 5 => "xoxr-", _ => "xapp-"
            };
            list.Add(new("slack", $"{slackPrefix}{Rand(upperNum, 10)}-{Rand(alphaNum, 12)}-{Rand(alphaNum, 16)}", true, "slack"));

            string stripePrefix = (i % 4) switch { 0 => "sk_live_", 1 => "sk_test_", 2 => "rk_live_", _ => "rk_test_" };
            list.Add(new("stripe", $"{stripePrefix}{Rand(alphaNum, 24 + i % 8)}", true, "stripe"));
            list.Add(new("huggingface", $"hf_{Rand(alphaNum, 34)}", true, "huggingface"));
            list.Add(new("npm", $"npm_{Rand(alphaNum, 36)}", true, "npm"));
            list.Add(new("jwt", $"eyJ{Rand(urlSafe, 24)}.eyJ{Rand(urlSafe, 36)}.{Rand(urlSafe, 43)}", true, "jwt"));

            string keyType = (i % 4) switch { 0 => "RSA ", 1 => "EC ", 2 => "OPENSSH ", _ => "" };
            list.Add(new("private_key",
                $"-----BEGIN {keyType}PRIVATE KEY-----\n{Rand(base64Chars, 64)}\n{Rand(base64Chars, 64)}\n{Rand(base64Chars, 32)}\n-----END {keyType}PRIVATE KEY-----",
                true, "private_key"));

            string webhook = (i % 6) switch
            {
                0 => $"https://hooks.slack.com/services/T{Rand(upperNum, 8)}/B{Rand(upperNum, 8)}/{Rand(alphaNum, 24)}",
                1 => $"https://discord.com/api/webhooks/{100000000000000000L + i}/{Rand(urlSafe, 64)}",
                2 => $"https://discordapp.com/api/webhooks/{200000000000000000L + i}/{Rand(urlSafe, 64)}",
                3 => $"https://open.feishu.cn/open-apis/bot/v2/hook/{Rand(hexLower, 8)}-{Rand(hexLower, 4)}-{Rand(hexLower, 4)}-{Rand(hexLower, 12)}",
                4 => $"https://oapi.dingtalk.com/robot/send?access_token={Rand(hexLower, 64)}",
                _ => $"https://qyapi.weixin.qq.com/cgi-bin/webhook/send?key={Rand(hexLower, 8)}-{Rand(hexLower, 4)}-{Rand(hexLower, 4)}-{Rand(hexLower, 12)}"
            };
            list.Add(new("webhook", webhook, true, "webhook"));

            string conn = (i % 6) switch
            {
                0 => $"postgres://svc_user:{Rand(alphaNum, 16)}@db0{i % 9}.example.test:5432/prod_app",
                1 => $"mysql://admin:{Rand(alphaNum, 18)}@10.0.1.{10 + i}:3306/orders?ssl=true",
                2 => $"mongodb+srv://app:{Rand(alphaNum, 20)}@cluster0.example.test/main",
                3 => $"redis://:{Rand(alphaNum, 24)}@cache.example.test:6379/0",
                4 => $"Server=db0{i % 9}.example.test;Database=app;User Id=sa;Password={Rand(alphaNum, 16)};",
                _ => $"Host=pg.example.test;Port=5432;Username=svc;Pwd={Rand(alphaNum, 16)};"
            };
            list.Add(new("connection_string", conn, true, "connection_string"));

            string param = (i % 8) switch
            {
                0 => "api_key", 1 => "apikey", 2 => "key", 3 => "token",
                4 => "access_token", 5 => "secret", 6 => "sig", _ => "signature"
            };
            list.Add(new("url_token", $"https://api.example.test/v1/items?page=1&{param}={Rand(urlSafe, 24 + i % 16)}&lang=zh", true, "url_token"));

            // 无已知前缀的高熵随机密钥（模拟 AWS Secret / 随机 API Secret / 32~96 位高熵令牌）
            int entLen = (i % 4) switch { 0 => 32, 1 => 40, 2 => 64, _ => 88 };
            string entChars = (i % 2 == 0) ? alphaNum : base64Chars;
            list.Add(new("high_entropy", $"API_SECRET={RandMixedSecret(entChars, entLen)}", true, "high_entropy"));
        }
        // 额外补充 40 条 32~40 位 Base62 随机高熵密钥 + 20 条中等熵 32 位随机密钥（字符集偏小但仍为真随机凭据，用于校准 4.3 vs 4.5 边界）
        for (int i = 0; i < 40; i++)
        {
            list.Add(new("high_entropy_32", $"WEBHOOK_SECRET={RandMixedSecret(alphaNum, 32 + (i % 9))}", true, "high_entropy"));
        }
        const string compactSecretChars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghjkmnpqrstuvwxyz23456789"; // 去易混字符 Base54，常见随机密钥表
        for (int i = 0; i < 20; i++)
        {
            // 生成熵值落在 [4.32, 4.49] 区间的合法 32 位随机密钥，对比 4.3 与 4.5 阈值的漏判差异
            while (true)
            {
                string cand = RandMixedSecret(compactSecretChars, 32);
                double h = ShannonEntropy(cand);
                if (h is >= 4.32 and <= 4.49)
                {
                    list.Add(new("high_entropy_border", $"SIGNING_SECRET={cand}", true, "high_entropy"));
                    break;
                }
            }
        }

        // 多片段与 .env 正例
        for (int i = 0; i < 10; i++)
        {
            string env = string.Join("\n",
                $"OPENAI_API_KEY=sk-proj-{Rand(urlSafe, 36)}",
                $"GITHUB_TOKEN=ghp_{Rand(alphaNum, 36)}",
                $"export DATABASE_URL=\"postgres://app:{Rand(alphaNum, 16)}@db.example.test:5432/app\"");
            list.Add(new("dotenv_multi", env, true, "openai", 3));
        }

        // ---- 反例：覆盖 12.4 全部 9 类 ----
        // 1. 长网址（不含敏感查询参数）
        for (int i = 0; i < 40; i++)
        {
            list.Add(new("neg_long_url",
                $"https://github.com/example-org/very-long-repository-name/blob/{Rand(hexLower, 40)}/src/components/ServiceProvider/AbstractHandlerV{i}.cs?ref_type=heads&tab=readme-ov-file#section-{Rand(alphaNum, 28)}",
                false));
        }
        // 2. SHA-1 / SHA-256（小写、大写、大小写混合）与 SRI integrity 哈希（sha256-/sha384-/sha512-）
        for (int i = 0; i < 40; i++)
        {
            string charset = (i % 3) switch { 0 => hexLower, 1 => hexLower.ToUpperInvariant(), _ => hexMixed };
            list.Add(new("neg_sha", Rand(charset, i % 2 == 0 ? 40 : 64), false));
        }
        for (int i = 0; i < 15; i++)
        {
            string alg = (i % 3) switch { 0 => "sha256", 1 => "sha384", _ => "sha512" };
            int len = alg == "sha256" ? 43 : alg == "sha384" ? 64 : 86;
            list.Add(new("neg_sri_hash", $"integrity=\"{alg}-{RandMixedSecret(base64Chars, len)}=\"", false));
        }
        // 3. Git 提交号（完整 SHA、短 SHA、提交日志行、range）
        for (int i = 0; i < 30; i++)
        {
            string c1 = Rand(hexLower, 40), c2 = Rand(hexLower, 40);
            string sample = (i % 3) switch
            {
                0 => $"commit {c1}\nAuthor: Dev <dev@example.test>\nDate: Thu Dec 17 2026",
                1 => $"{c1[..12]}..{c2[..12]}",
                _ => $"git cherry-pick {c1}"
            };
            list.Add(new("neg_git_commit", sample, false));
        }
        // 4. GUID / UUID
        for (int i = 0; i < 30; i++)
        {
            var g = Guid.NewGuid();
            string sample = (i % 3) switch
            {
                0 => g.ToString("D"),
                1 => g.ToString("N").ToUpperInvariant(),
                _ => "{" + g.ToString("D").ToUpperInvariant() + "}"
            };
            list.Add(new("neg_guid", sample, false));
        }
        // 5. Base64 图片（data URI、> 512 字符大图、短 PNG/JPEG/GIF/WebP/SVG Base64）
        for (int i = 0; i < 30; i++)
        {
            string sample = (i % 5) switch
            {
                0 => $"data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAA{RandMixedSecret(base64Chars, 120)}",
                1 => RandMixedSecret(base64Chars, 640 + i * 20) + "==",
                2 => "iVBORw0KGgo" + RandMixedSecret(base64Chars, 120),
                3 => "/9j/4" + RandMixedSecret(base64Chars, 140),
                _ => "R0lGODlh" + RandMixedSecret(base64Chars, 96)
            };
            list.Add(new("neg_base64_image", sample, false));
        }
        // 6. 文件路径与含哈希文件名
        string[] sampleExts = ["png", "jpg", "pdf", "zip", "dll", "cs", "js", "json", "md", "docx"];
        for (int i = 0; i < 40; i++)
        {
            string ext = sampleExts[i % sampleExts.Length];
            string sample = (i % 4) switch
            {
                0 => $@"C:\Users\你\Projects\Workspace2026\Artifacts\Release\Build_{RandMixedSecret(alphaNum, 34)}.{ext}",
                1 => $@"\\fileserver01\shared\releases\v2.1.0\Package_{RandMixedSecret(alphaNum, 32)}.{ext}",
                2 => $"/usr/local/share/app/assets/chunks/vendor.{RandMixedSecret(alphaNum, 32)}.min.{ext}",
                _ => $"Screenshot_20261217_{RandMixedSecret(alphaNum, 28)}.{ext}"
            };
            list.Add(new("neg_file_path", sample, false));
        }
        // 7. 驼峰长标识符、点分包名、蛇形符号
        string[] camelSamples =
        [
            "AbstractSingletonProxyFactoryBean2026ControllerImpl",
            "HttpClientFactoryRetryPolicyV2ConfigurationProvider",
            "DefaultAuthenticationManagerBuilderV3AdapterFactory",
            "WindowsDesktopCompositionVisualSurfaceRendererV2026",
            "ClipboardHistorySensitiveDetectionPipelineRunner2026",
            "ApplicationConfigurationPropertyBindingResolverV2",
            "DistributedTransactionCoordinatorSessionManagerV3",
            "EnterpriseServiceBusMessageSerializationHandlerV4",
            "AsynchronousFileTransferChunkVerificationWorkerV2",
            "MultiTenantDatabaseConnectionPoolMonitorService2026",
            "InternalResourceViewResolverTemplateEngineFactoryV2",
            "ConcurrentDictionarySnapshotIteratorEnumeratorV3",
            "ReactiveStreamBackpressureSubscriptionScheduler2026",
            "HierarchicalNamespacePermissionEvaluatorProviderV2",
            "IncrementalFullTextSearchIndexSegmentMergerV2026",
            "com.example.platform.auth.OAuth2TokenValidatorV3Impl",
            "Pane.Services.Clipboard.ClipboardHistoryStorageV2",
            "org.springframework.web.servlet.DispatcherServletV2",
            "my_super_long_service_configuration_handler_v2_Impl",
            "default-application-security-filter-chain-v2-Bean"
        ];
        foreach (string id in camelSamples)
            list.Add(new("neg_camel_identifier", id, false));
        // 再组合生成 20 个不同长度的驼峰长标识符
        string[] words = ["Abstract", "Default", "Factory", "Service", "Manager", "Handler", "Provider", "Resolver", "Builder", "Adapter", "Monitor", "Session", "Context", "Pipeline", "Registry", "Validator", "Renderer", "Storage", "Snapshot", "Controller"];
        for (int i = 0; i < 20; i++)
        {
            var sb = new StringBuilder();
            for (int w = 0; w < 5; w++) sb.Append(words[(i * 3 + w * 7) % words.Length]);
            sb.Append("V").Append(2 + (i % 9));
            sb.Append(words[(i * 5 + 1) % words.Length]);
            list.Add(new("neg_camel_identifier", sb.ToString(), false));
        }
        // 8. 中文段落与中英混排
        string[] zhSamples =
        [
            "明天下午三点在三号会议室同步季度进度，请各位提前整理好文档并发到共享目录。",
            "Pane 是一款面向 Windows 11 的轻量级效率工具，整合了快速启动、鼠标手势、剪贴板历史和截图贴图等功能。",
            "本地测试请统一使用临时数据目录 PANE_DATA_DIR 与隔离实例 PANE_INSTANCE，避免干扰日常桌面环境。",
            "系统升级完成后，旧版本导出的压缩包可以直接导入，新版本写出的索引在降级回旧版本时会自动忽略不认识的字段。",
            "本次排查确认：跨进程读取窗口标题通过内核直接返回文本，不会向目标窗口发送阻塞消息，可以安全用于后台捕获流程。",
            "在多设备同步场景下，剪贴板条目仍沿用既有的端到端加密通道，本机敏感识别结果和来源标记不写入云端同步记录。",
            "这是一段包含版本号 v2.1.0-beta.20261217 与日期 2026-12-17T10:32:05+08:00 的普通发布说明，不含有任何凭据信息。",
            "用户可在设置中调整主题色、磨砂透明度、圆角半径与动效速度，所有参数即时生效且无需重启主程序。",
            "为了控制常驻内存占用，后台补扫采用每批 200 条的游标分批策略，不在持有历史锁期间执行正则或熵值计算。",
            "如果需要在命令行里调用接口，可以先运行 pane guide 查看全部可用命令与退出码约定。"
        ];
        for (int i = 0; i < 30; i++)
            list.Add(new("neg_chinese", zhSamples[i % zhSamples.Length] + $"（段落序号 {i + 1}）", false));
        // 9. 颜色值
        string[] colorSamples =
        [
            "#fff", "#000", "#5874C9", "#FF5874C9", "#1f2329", "#A8C8F0",
            "rgb(88, 116, 201)", "rgba(31, 35, 41, 0.85)", "hsl(225, 51%, 57%)",
            "oklab(0.584 -0.021 -0.118)", "rgba(255, 255, 255, 1.0)", "#8EA6E8"
        ];
        foreach (string c in colorSamples)
            list.Add(new("neg_color", c, false));

        return list;
    }

    static double ShannonEntropy(string s)
    {
        Span<int> freq = stackalloc int[128];
        foreach (char c in s) if (c < 128) freq[c]++;
        double h = 0, inv = 1.0 / s.Length;
        for (int i = 0; i < 128; i++)
        {
            if (freq[i] == 0) continue;
            double p = freq[i] * inv;
            h -= p * Math.Log2(p);
        }
        return h;
    }

    static (int Tp, int Fn, int Fp, int Tn, List<string> FnDetails, List<string> FpDetails) EvaluateDataset(
        List<SampleCase> samples, EntropyOptions options)
    {
        int tp = 0, fn = 0, fp = 0, tn = 0;
        var fnList = new List<string>();
        var fpList = new List<string>();
        foreach (var s in samples)
        {
            var clipKind = ClipboardClassifier.Classify(s.Text);
            var res = SensitiveDetector.Evaluate(clipKind, s.Text, ClipSourceMarkers.None, null, true, options);
            if (s.ExpectSensitive)
            {
                bool kindOk = s.ExpectKind == null || res.Kind == s.ExpectKind;
                bool partsOk = s.ExpectParts == null || res.Parts.Count == s.ExpectParts;
                if (res.Sensitive && kindOk && partsOk) tp++;
                else
                {
                    fn++;
                    fnList.Add($"{s.Category}: got Sensitive={res.Sensitive}, Kind={res.Kind}, Parts={res.Parts.Count}");
                }
            }
            else
            {
                if (!res.Sensitive) tn++;
                else
                {
                    fp++;
                    fpList.Add($"{s.Category}: falsely hit Kind={res.Kind}, Hint={res.Hint}, Text={s.Text[..Math.Min(60, s.Text.Length)]}");
                }
            }
        }
        return (tp, fn, fp, tn, fnList, fpList);
    }

    static void RunSampleDatasetAndCalibration()
    {
        var samples = BuildSampleDataset();
        int posTotal = samples.Count(s => s.ExpectSensitive);
        int negTotal = samples.Count(s => !s.ExpectSensitive);

        // 对照 1：严格 6.4 初值（4.3 / 4.8，未启用代码标识符与 Base64 媒体头/SRI 过滤）
        var rawInitial = new EntropyOptions(32, 512, 4.3, 4.8, FilterIdentifiers: false, FilterBase64Media: false);
        var rRaw = EvaluateDataset(samples, rawInitial);

        // 对照 2：6.4 初值阈值（4.3 / 4.8）+ 结构与媒体头/SRI 过滤（当前默认口径）
        var rDefault = EvaluateDataset(samples, SensitiveDetector.DefaultEntropy);

        // 对照 3：放宽阈值（4.2 / 4.7）+ 过滤，观察 32 位随机串召回与反例误判变化
        var relaxed = new EntropyOptions(32, 512, 4.2, 4.7, FilterIdentifiers: true, FilterBase64Media: true);
        var rRelaxed = EvaluateDataset(samples, relaxed);

        // 对照 4：更严格阈值（4.5 / 5.0）+ 过滤，观察对 32 位合法随机密钥的漏判影响
        var stricter = new EntropyOptions(32, 512, 4.5, 5.0, FilterIdentifiers: true, FilterBase64Media: true);
        var rStrict = EvaluateDataset(samples, stricter);

        Console.WriteLine($"DATASET total={samples.Count} pos={posTotal} neg={negTotal}");
        Console.WriteLine($"  raw(4.3/4.8,no-filter):     TP={rRaw.Tp}/{posTotal} FN={rRaw.Fn} ({100.0 * rRaw.Fn / posTotal:F2}%) | TN={rRaw.Tn}/{negTotal} FP={rRaw.Fp} ({100.0 * rRaw.Fp / negTotal:F2}%)");
        Console.WriteLine($"  calibrated(4.3/4.8+filter): TP={rDefault.Tp}/{posTotal} FN={rDefault.Fn} ({100.0 * rDefault.Fn / posTotal:F2}%) | TN={rDefault.Tn}/{negTotal} FP={rDefault.Fp} ({100.0 * rDefault.Fp / negTotal:F2}%)");
        Console.WriteLine($"  relaxed(4.2/4.7+filter):    TP={rRelaxed.Tp}/{posTotal} FN={rRelaxed.Fn} ({100.0 * rRelaxed.Fn / posTotal:F2}%) | TN={rRelaxed.Tn}/{negTotal} FP={rRelaxed.Fp} ({100.0 * rRelaxed.Fp / negTotal:F2}%)");
        Console.WriteLine($"  strict(4.5/5.0+filter):     TP={rStrict.Tp}/{posTotal} FN={rStrict.Fn} ({100.0 * rStrict.Fn / posTotal:F2}%) | TN={rStrict.Tn}/{negTotal} FP={rStrict.Fp} ({100.0 * rStrict.Fp / negTotal:F2}%)");

        if (rRaw.FpDetails.Count > 0)
        {
            var grouped = rRaw.FpDetails.GroupBy(x => x.Split(':')[0]).Select(g => $"{g.Key}={g.Count()}");
            Console.WriteLine($"  raw FP breakdown: {string.Join(", ", grouped)}");
        }
        foreach (var err in rDefault.FnDetails.Take(10)) Console.WriteLine($"  [FN@4.3] {err}");
        foreach (var err in rDefault.FpDetails.Take(10)) Console.WriteLine($"  [FP@4.3] {err}");
        foreach (var err in rRelaxed.FpDetails.Take(10)) Console.WriteLine($"  [FP@4.2] {err}");

        // 6.2 每种已知前缀随机假 key 与 .env 多片段漏判率必须严格为 0%
        int knownPrefixFn = rDefault.FnDetails.Count(d => !d.StartsWith("high_entropy", StringComparison.Ordinal));
        Check(knownPrefixFn == 0, $"6.2 已知前缀漏判应为 0，实际={knownPrefixFn}");
        Check(100.0 * rDefault.Fn / posTotal <= 1.0, $"总漏判率应 <= 1.0%，实际 FN={rDefault.Fn}/{posTotal}");
        Check(rDefault.Fp == 0, $"反例误判应为 0，实际 FP={rDefault.Fp}");
    }

    static void TestSensitiveHints()
    {
        // webhook
        string wh = SensitiveHint.ForPart("webhook", "https://hooks.slack.com/services/T12345678/B12345678/abcDEF12345678903kXz");
        Check(wh == "https://hooks.slack.com/…3kXz", $"webhook hint: {wh}");

        // URL connection_string（绝不含用户名、密码）
        string urlConn = SensitiveHint.ForPart("connection_string", "postgres://admin:SuperSecretPass99@db.example.test:5432/prod_db");
        Check(urlConn == "postgres://db.example.test:5432/…d_db", $"url conn hint: {urlConn}");
        Check(!urlConn.Contains("admin") && !urlConn.Contains("SuperSecretPass99"), "url conn hint 不含凭据");

        // 无路径的 redis URL connection_string（末 4 位不能泄露密码）
        string redisConn = SensitiveHint.ForPart("connection_string", "redis://:TopSecret9999@10.0.0.5:6379");
        Check(redisConn == "redis://10.0.0.5:6379/…" && !redisConn.Contains("TopSecret"), $"redis conn hint: {redisConn}");

        // 分号式 connection_string
        string semiConn = SensitiveHint.ForPart("connection_string", "Server=db01.example.test;Database=main;Password=VerySecret123;");
        Check(semiConn == "db01.example.test…" && !semiConn.Contains("VerySecret"), $"semi conn hint: {semiConn}");
        string hostConn = SensitiveHint.ForPart("connection_string", "Host=pg.internal.test;Port=5432;Pwd=MyPwd456");
        Check(hostConn == "pg.internal.test…", $"host conn hint: {hostConn}");

        // private_key
        string pk = SensitiveHint.ForPart("private_key", "-----BEGIN RSA PRIVATE KEY-----\nMIIEowIBAAKCAQEA1234567890abcdef\nXYZ9876543210ab12\n-----END RSA PRIVATE KEY-----");
        Check(pk == "BEGIN RSA PRIVATE KEY…ab12", $"private key hint: {pk}");
        string pkPlain = SensitiveHint.ForPart("private_key", "-----BEGIN PRIVATE KEY-----\nMIIEvQIBADANBgkqhkiG9w0BAQEFAASCBKcwggSjAgEAAoIBAQD1234567890WXYZ\n-----END PRIVATE KEY-----");
        Check(pkPlain == "BEGIN PRIVATE KEY…WXYZ", $"plain private key hint: {pkPlain}");

        // 长度档位（>=20, 9~19, <=8, >256, 含空白）
        Check(SensitiveHint.ForPart("openai", "sk-proj-1234567890abcdefab12") == "sk-p…ab12", ">=20 hint");
        Check(SensitiveHint.ForPart("sk", "abcd12345efgh") == "ab…gh", "9~19 hint");
        Check(SensitiveHint.ForPart("sk", "12345678") == "••••", "<=8 hint");
        Check(SensitiveHint.ForPart("sk", new string('A', 257)) == "••••", ">256 hint");
        Check(SensitiveHint.ForWholeText("has space secretvalue") == "••••", "无片段含空白 hint");
        Check(SensitiveHint.ForWholeText(null) == "••••", "图片/文件 null 正文 hint");
        Check(SensitiveHint.ForWholeText("mySecretToken1234567890") == "mySe…7890", "无片段单 token hint");
    }

    static void TestPartsLabelsAndLimits()
    {
        // .env / export / YAML / JSON 标签提取
        string k1 = "sk-proj-AAAABBBBCCCCDDDDEEEE11112222";
        string k2 = "ghp_1234567890ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        string k3 = "AIzaSyA1B2C3D4E5F6G7H8I9J0K1L2M3N4O5P6Q";
        string k4 = "hf_abcdefghijklmnopqrstuvwxyz12345678";
        string multi = string.Join("\n",
            $"OPENAI_API_KEY={k1}",
            $"export GITHUB_TOKEN=\"{k2}\"",
            $"google_api_key: {k3}",
            $"  \"hf_token\": \"{k4}\",");

        var res = SensitiveDetector.Evaluate(ClipKind.Text, multi, ClipSourceMarkers.None, null, true);
        Check(res.Sensitive && res.Parts.Count == 4, $"多片段数量={res.Parts.Count}");
        Check(res.Parts[0].Index == 1 && res.Parts[0].Kind == "openai" && res.Parts[0].Label == "OPENAI_API_KEY" && multi.Substring(res.Parts[0].Start, res.Parts[0].Length) == k1, "part 1");
        Check(res.Parts[1].Index == 2 && res.Parts[1].Kind == "github" && res.Parts[1].Label == "GITHUB_TOKEN" && multi.Substring(res.Parts[1].Start, res.Parts[1].Length) == k2, "part 2");
        Check(res.Parts[2].Index == 3 && res.Parts[2].Kind == "google_api" && res.Parts[2].Label == "google_api_key" && multi.Substring(res.Parts[2].Start, res.Parts[2].Length) == k3, "part 3");
        Check(res.Parts[3].Index == 4 && res.Parts[3].Kind == "huggingface" && res.Parts[3].Label == "hf_token" && multi.Substring(res.Parts[3].Start, res.Parts[3].Length) == k4, "part 4");
        Check(res.Kind == "openai" && res.Hint == res.Parts[0].Hint, "整条 kind/hint 取第 1 个片段");

        // URL 里的 url_token：片段只是参数值，且不误把 https 当 label
        string urlWithTok = "https://api.example.test/v1/query?api_key=FakeTokenValue1234567890&limit=10";
        var urlRes = SensitiveDetector.Evaluate(ClipKind.Link, urlWithTok, ClipSourceMarkers.None, null, true);
        Check(urlRes.Sensitive && urlRes.Kind == "url_token" && urlRes.Parts.Count == 1, "url_token 命中");
        Check(urlWithTok.Substring(urlRes.Parts[0].Start, urlRes.Parts[0].Length) == "FakeTokenValue1234567890", "url_token 片段仅含参数值");
        Check(urlRes.Parts[0].Label == null, "url_token 不误提 label");

        // 词边界：紧贴在字母数字后面的 sk- 不应命中
        var boundary = SensitiveDetector.Evaluate(ClipKind.Text, "prefixsk-proj-AAAABBBBCCCCDDDDEEEE1111", ClipSourceMarkers.None, null, false);
        Check(!boundary.Sensitive, "词边界约束：前为字母时不命中 known prefix");

        // 超过 32 个片段：最多记 32 个，整条照样敏感（6.3）
        var sbMany = new StringBuilder();
        for (int i = 0; i < 40; i++)
            sbMany.AppendLine($"KEY_{i:D2}=sk-proj-Part{i:D2}AAAABBBBCCCCDDDDEEEE1111");
        var manyRes = SensitiveDetector.Evaluate(ClipKind.Text, sbMany.ToString(), ClipSourceMarkers.None, null, false);
        Check(manyRes.Sensitive && manyRes.Parts.Count == 32 && manyRes.Parts[^1].Index == 32, $"片段上限 32，实际={manyRes.Parts.Count}");

        // 超过 64 KiB：只跑规则 2，不跑高熵（6.1）
        string pad = new('中', 24000); // ~72 KB UTF-8
        string highEnt = "Zp9Qm4Lx7Kr2Vn8Wt5Hy3Jc6Bf1Gd0Ns9Pq4";
        var bigEntropyOnly = SensitiveDetector.Evaluate(ClipKind.Text, pad + "\n" + highEnt, ClipSourceMarkers.None, null, true);
        Check(!bigEntropyOnly.Sensitive, ">64KB 跳过高熵扫描");
        var bigWithPrefix = SensitiveDetector.Evaluate(ClipKind.Text, pad + "\n" + k1, ClipSourceMarkers.None, null, true);
        Check(bigWithPrefix.Sensitive && bigWithPrefix.Kind == "openai", ">64KB 仍识别已知前缀");

        // EntropyDetection 关闭时只用规则 1、2、4；同时验证 NAME=高熵值 精确切出值并提取 Label（不吞变量名和等号）
        string envHighEnt = $"API_SECRET={highEnt}=";
        var entOn = SensitiveDetector.Evaluate(ClipKind.Text, envHighEnt, ClipSourceMarkers.None, null, true);
        var entOff = SensitiveDetector.Evaluate(ClipKind.Text, envHighEnt, ClipSourceMarkers.None, null, false);
        Check(entOn.Sensitive && entOn.Kind == "high_entropy" && entOn.Parts.Count == 1
            && entOn.Parts[0].Label == "API_SECRET"
            && envHighEnt.Substring(entOn.Parts[0].Start, entOn.Parts[0].Length) == highEnt + "="
            && !entOff.Sensitive, "高熵开关控制规则 3 且不吞变量名等号");
    }

    static async Task TestSourceMarkersAndManualFlags()
    {
        string root = TestResults.NewDirectory("200-markers-");
        var settings = new SettingsStore(root, Defaults());
        settings.Save(Defaults());

        // A. 用假 IClipboardCapturePlatform 验证 HonorExcludeMarker 开 / 关与来源标记、窗口标题透传（12.2 #11）
        var platform = new CaptureFake();
        var log = new ClipboardLog(root);
        var captured = new List<ClipboardContent>();
        Task RunSync(Action a) { a(); return Task.CompletedTask; }

        // HonorExcludeMarker = true（默认）：带 ExcludeClipboardContentFromMonitorProcessing 不进历史
        platform.Value = new ClipboardContent(Text: "plain password", Program: "keepass.exe", Source: "KeePass",
            Exclude: true, WindowTitle: "Vault - KeePass");
        var cap = new ClipboardCapture(platform, () => settings.Current.Clipboard, log, captured.Add, RunSync);
        await cap.Capture(1, default);
        Check(captured.Count == 0, "12.2#11 HonorExcludeMarker 开时不进历史");

        // HonorExcludeMarker = false：带标记的内容进历史，且保留标记与窗口标题
        settings.Save(settings.Current with { Clipboard = settings.Current.Clipboard with { HonorExcludeMarker = false } });
        await cap.Capture(1, default);
        Check(captured.Count == 1 && captured[0].Exclude && captured[0].WindowTitle == "Vault - KeePass", "12.2#11 HonorExcludeMarker 关时进历史并保留标记和窗口标题");

        // B. 能力停用时仅记录 Markers 与 WindowTitle，不做识别；能力启用后补扫识别为 marked
        var source = new FakeSource();
        var writer = new FakeWriter();
        var images = new FakeImages();
        string markedTextId, markedFileId, keyId;
        using (var history = new ClipboardHistory(settings, source, writer, images))
        {
            await history.Ready;
            // 能力未启用（默认 sensitiveEnabled == false）
            source.Emit(captured[0]);
            source.Emit(new ClipboardContent(Files: [@"C:\Users\你\secret.kdbx"], Program: "explorer.exe", Source: "Explorer", History: 0, WindowTitle: "秘密目录"));
            source.Emit(new ClipboardContent(Text: "sk-proj-TestKey1234567890ABCDEFGHIJKL", Program: "msedge.exe", Source: "Microsoft Edge", WindowTitle: "API keys - OpenAI Platform"));

            var snapDisabled = history.Snapshot();
            Check(snapDisabled.Count == 3 && snapDisabled.All(e => e.Sensitivity == null), "能力停用时不做识别");
            Check(snapDisabled.Any(e => e.WindowTitle == "Vault - KeePass") && snapDisabled.Any(e => e.WindowTitle == "API keys - OpenAI Platform"), "停用时已记录 WindowTitle");

            markedTextId = snapDisabled.Single(e => e.Text == "plain password").Id;
            markedFileId = snapDisabled.Single(e => e.Kind == ClipKind.Files).Id;
            keyId = snapDisabled.Single(e => e.Text?.StartsWith("sk-proj-") == true).Id;

            // 启用敏感识别并补扫
            using var scanner = new ClipboardSensitiveScanner(history, settings, batchSize: 10, persistIntervalMs: 500, batchYieldMs: 0);
            scanner.Start();
            await scanner.WaitForIdleAsync();

            var snapEnabled = history.Snapshot();
            var markedText = snapEnabled.Single(e => e.Id == markedTextId);
            var markedFile = snapEnabled.Single(e => e.Id == markedFileId);
            var keyEntry = snapEnabled.Single(e => e.Id == keyId);

            Check(markedText.Sensitivity is { Sensitive: true, Kind: "marked", Hint: "••••" }
                && markedText.Sensitivity.Reasons.Contains(SensitiveReason.SourceMarker), "12.2#11 来源标记普通文字判为 marked");
            Check(markedFile.Sensitivity is { Sensitive: true, Kind: "marked", Hint: "••••" }
                && markedFile.Sensitivity.Reasons.Contains(SensitiveReason.SourceMarker), "6.1 来源标记文件条目同样生效");
            Check(keyEntry.Sensitivity is { Sensitive: true, Kind: "openai" }
                && keyEntry.Sensitivity.Reasons.Contains(SensitiveReason.KnownPrefix), "已知前缀条目补扫识别");

            // C. 手动取消优先于自动规则，Restart 重扫也不标回（6.1、11.2）
            history.SetSensitive(keyId, false);
            var canceled = history.Snapshot().Single(e => e.Id == keyId);
            Check(canceled.Sensitivity is { Sensitive: false, Manual: false }, "手动取消敏感");

            scanner.Restart();
            await scanner.WaitForIdleAsync();
            var afterRescan = history.Snapshot().Single(e => e.Id == keyId);
            Check(afterRescan.Sensitivity is { Sensitive: false, Manual: false, Version: SensitiveDetector.CurrentVersion }, "重扫不覆盖手动取消");

            // 恢复自动识别（SetSensitive(id, null)）
            history.SetSensitive(keyId, null);
            var restored = history.Snapshot().Single(e => e.Id == keyId);
            Check(restored.Sensitivity is { Sensitive: true, Kind: "openai", Manual: null }, "null 恢复自动识别");

            // 手动标普通条目为敏感
            source.Emit(new ClipboardContent(Text: "普通备忘录内容", Program: "notepad.exe", Source: "记事本"));
            var plainId = history.Snapshot().Single(e => e.Text == "普通备忘录内容").Id;
            history.SetSensitive(plainId, true);
            var manualEntry = history.Snapshot().Single(e => e.Id == plainId);
            Check(manualEntry.Sensitivity is { Sensitive: true, Kind: "manual", Manual: true }
                && manualEntry.Sensitivity.Reasons.Contains(SensitiveReason.Manual), "手动标为敏感");

            // 关闭高熵开关后 Restart 重扫：原高熵条目变非敏感，手动标记仍保留
            string highEntText = "Zp9Qm4Lx7Kr2Vn8Wt5Hy3Jc6Bf1Gd0Ns9Pq4";
            source.Emit(new ClipboardContent(Text: highEntText, Program: "code.exe", Source: "VS Code"));
            var highEntId = history.Snapshot().Single(e => e.Text == highEntText).Id;
            var highEntEvaluated = scanner.EnsureEvaluated(highEntId)!;
            Check(highEntEvaluated.Sensitivity is { Sensitive: true, Kind: "high_entropy" }, "当场识别高熵条目");

            settings.Save(settings.Current with { Agent = new AgentSettings(EntropyDetection: false) });
            scanner.Restart();
            await scanner.WaitForIdleAsync();
            Check(history.Snapshot().Single(e => e.Id == highEntId).Sensitivity is { Sensitive: false }, "关闭高熵并重扫后不再标为高熵敏感");
            Check(history.Snapshot().Single(e => e.Id == plainId).Sensitivity is { Sensitive: true, Manual: true }, "重扫保留手动标记");

            // 复制新条目在持久化批次里自动识别（不拖慢 Capture）
            source.Emit(new ClipboardContent(Text: "ghp_1234567890ABCDEFGHIJKLMNOPQRSTUVWXYZ", Program: "pwsh.exe", Source: "PowerShell", WindowTitle: "终端"));
            var freshId = history.Snapshot().Single(e => e.Source == "PowerShell").Id;
            // 等待 200ms 持久化批次跑完
            var swWait = Stopwatch.StartNew();
            while (swWait.ElapsedMilliseconds < 3000)
            {
                if (history.Snapshot().Single(e => e.Id == freshId).Sensitivity != null) break;
                await Task.Delay(25);
            }
            var fresh = history.Snapshot().Single(e => e.Id == freshId);
            Check(fresh.Sensitivity is { Sensitive: true, Kind: "github" }, "新复制在持久化批次内完成识别");
        }

        // 重启后从硬盘重新加载，验证 Markers / Sensitivity / WindowTitle 完整落盘
        var diskClips = new ClipboardStorage().Load(Path.Combine(root, "clipboard", "history.json"));
        Check(diskClips.Single(c => c.Entry.Id == markedTextId).Markers == ClipSourceMarkers.ExcludeFromMonitor, "StoredClip.Markers 持久化");
        Check(diskClips.Single(c => c.Entry.Id == markedFileId).Markers == ClipSourceMarkers.NoHistory, "StoredClip.Markers NoHistory 持久化");
        Check(diskClips.Single(c => c.Entry.Id == markedTextId).Entry.WindowTitle == "Vault - KeePass", "WindowTitle 持久化");
        Check(diskClips.Single(c => c.Entry.Id == keyId).Entry.Sensitivity is { Sensitive: true, Kind: "openai" }, "Sensitivity 持久化");
    }

    static async Task TestStorageCompatibilityAndExportImport()
    {
        string root = TestResults.NewDirectory("200-compat-");
        Directory.CreateDirectory(root);

        // 1. 旧版 settings.json（无 Agent 字段 / 空 Agent 对象）加载后 Agent.EntropyDetection == true（11.5）
        var store = new SettingsStore(root, Defaults());
        string fullSettingsJson = JsonSerializer.Serialize(Defaults(), SettingsJson.Default.PaneSettings);
        var oldSettingsNode = JsonNode.Parse(fullSettingsJson)!.AsObject();
        oldSettingsNode.Remove("Agent");
        File.WriteAllText(Path.Combine(root, "settings.json"), oldSettingsNode.ToJsonString());
        bool corrupt = false;
        store.CorruptFile += (_, _) => corrupt = true;
        store.Load();
        Check(!corrupt && store.Current.Agent.EntropyDetection, "旧 settings.json 缺 Agent 字段默认 EntropyDetection=true");

        oldSettingsNode["Agent"] = new JsonObject();
        File.WriteAllText(Path.Combine(root, "settings.json"), oldSettingsNode.ToJsonString());
        store.Load();
        Check(!corrupt && store.Current.Agent.EntropyDetection, "settings.json 空 Agent 对象默认 EntropyDetection=true");

        // 2. 旧版 v2 history.json（不含 Markers / Sensitivity / WindowTitle）可读，默认值 None / null / null
        string oldIndexPath = Path.Combine(root, "legacy-v2.json");
        var legacyIdx = new LegacyClipboardIndexV2(2, [], [
            new LegacyStoredClipV2(
                new LegacyClipEntryV2(Guid.NewGuid().ToString("N"), ClipKind.Text, "old entry", null, null, null, null, "Notepad", null, DateTimeOffset.UtcNow, false),
                "t:abc")
        ]);
        File.WriteAllText(oldIndexPath, JsonSerializer.Serialize(legacyIdx, LegacyClipboardJson.Default.LegacyClipboardIndexV2));
        var loadedOld = new ClipboardStorage().LoadIndex(oldIndexPath);
        Check(loadedOld.Entries.Length == 1
            && loadedOld.Entries[0].Markers == ClipSourceMarkers.None
            && loadedOld.Entries[0].Entry.Sensitivity == null
            && loadedOld.Entries[0].Entry.WindowTitle == null, "旧版 history.json 读出默认值");

        // 3. 降级到旧版本：新版写出的 history.json 被旧版 DTO 反序列化不报错
        string newIndexPath = Path.Combine(root, "new-v2.json");
        var sens = SensitiveDetector.Evaluate(ClipKind.Text, "sk-proj-DowngradeTest1234567890ABCDEFGH", ClipSourceMarkers.ExcludeFromMonitor, null, true);
        var newClip = new StoredClip(
            new ClipEntry(Guid.NewGuid().ToString("N"), ClipKind.Text, "sk-proj-DowngradeTest1234567890ABCDEFGH", null, null, null, null, "Edge", null, DateTimeOffset.UtcNow, true)
            {
                Sensitivity = sens,
                WindowTitle = "API Keys - Edge"
            },
            "t:xyz")
        { Markers = ClipSourceMarkers.ExcludeFromMonitor | ClipSourceMarkers.NoCloud };
        new ClipboardStorage().SaveIndex(newIndexPath, new ClipboardIndex(2, [], [newClip]), _ => { });

        var downgraded = JsonSerializer.Deserialize(File.ReadAllText(newIndexPath), LegacyClipboardJson.Default.LegacyClipboardIndexV2);
        Check(downgraded != null && downgraded.Entries.Length == 1 && downgraded.Entries[0].Entry.Text == newClip.Entry.Text && downgraded.Entries[0].Entry.Pinned,
            "降级到旧版本时忽略新字段且不报错");

        // 4. 导出数据与导入验证（6.8、12.2 #13）：agent\ 不进导出，Agent 设置不进导出，history.json 含敏感标记/来源标记/窗口标题
        string srcDir = Path.Combine(root, "src");
        var srcStore = new SettingsStore(srcDir, Defaults());
        srcStore.Save(Defaults() with { Agent = new AgentSettings(EntropyDetection: false) });
        new ClipboardStorage().SaveIndex(Path.Combine(srcDir, "clipboard", "history.json"), new ClipboardIndex(2, [], [newClip]), _ => { });
        // 在 agent\ 下放假文件验证绝不被导出
        Directory.CreateDirectory(Path.Combine(srcDir, "agent", "secrets"));
        File.WriteAllText(Path.Combine(srcDir, "agent", "vault.json"), "{\"secrets\":[]}");
        File.WriteAllText(Path.Combine(srcDir, "agent", "calls.jsonl"), "{\"command\":\"clip list\"}\n");
        File.WriteAllText(Path.Combine(srcDir, "agent", "secrets", "sec_fake"), "encrypted-bytes");

        string zipPath = Path.Combine(root, "export.zip");
        var transfer = new DataStorage(srcStore, () => null, () => { });
        await transfer.ExportAsync(zipPath, new DataExportOptions(true, false, ClipboardExport.TextOnly), null, default);

        using (var archive = ZipFile.OpenRead(zipPath))
        {
            var entryNames = archive.Entries.Select(e => e.FullName).ToArray();
            Check(!entryNames.Any(n => n.StartsWith("agent/", StringComparison.OrdinalIgnoreCase)), "12.2#13 导出包不含 agent/ 目录任何文件");

            using var srSettings = new StreamReader(archive.GetEntry("settings/settings.json")!.Open());
            var exportedSettings = JsonNode.Parse(srSettings.ReadToEnd())!.AsObject();
            Check(exportedSettings["Agent"] == null, "Agent 设置本机专属，不进导出包");

            using var srHistory = new StreamReader(archive.GetEntry("clipboard/history.json")!.Open());
            var exportedIndex = JsonSerializer.Deserialize(srHistory.ReadToEnd(), ClipboardJson.Default.ClipboardIndex)!;
            Check(exportedIndex.Entries.Length == 1
                && exportedIndex.Entries[0].Markers == (ClipSourceMarkers.ExcludeFromMonitor | ClipSourceMarkers.NoCloud)
                && exportedIndex.Entries[0].Entry.WindowTitle == "API Keys - Edge"
                && exportedIndex.Entries[0].Entry.Sensitivity is { Sensitive: true, Kind: "openai" },
                "12.2#13 导出包 history.json 保留敏感标记、来源标记和窗口标题");
        }

        // 导入到新目录：保留敏感标记/来源标记/窗口标题，本机 Agent 设置不被覆盖
        string dstDir = Path.Combine(root, "dst");
        var dstStore = new SettingsStore(dstDir, Defaults());
        dstStore.Save(Defaults() with { Agent = new AgentSettings(EntropyDetection: true) });
        var dstTransfer = new DataStorage(dstStore, () => null, () => { });
        await dstTransfer.StageImportAsync(zipPath, new DataImportOptions(true, false, true, DataImportMode.Replace), null, default);
        StorageRecovery.RecoverAll(dstDir);
        dstStore.Load();
        Check(dstTransfer.LastImport?.Error == null, "新版导出包导入成功");
        Check(dstStore.Current.Agent.EntropyDetection, "导入后保留本机 AgentSettings");

        var importedClips = new ClipboardStorage().LoadIndex(Path.Combine(dstDir, "clipboard", "history.json")).Entries;
        Check(importedClips.Length == 1
            && importedClips[0].Markers == (ClipSourceMarkers.ExcludeFromMonitor | ClipSourceMarkers.NoCloud)
            && importedClips[0].Entry.WindowTitle == "API Keys - Edge"
            && importedClips[0].Entry.Sensitivity is { Sensitive: true, Kind: "openai" },
            "6.8 导入后完整保留敏感标记、来源标记和窗口标题");

        // 导入旧版导出包（history.json 不含新字段）：不报错
        string oldZipPath = Path.Combine(root, "old-export.zip");
        using (var oldZip = ZipFile.Open(oldZipPath, ZipArchiveMode.Create))
        {
            void PutZip(string name, string text) { using var w = new StreamWriter(oldZip.CreateEntry(name).Open()); w.Write(text); }
            PutZip("manifest.json", new JsonObject
            {
                ["format"] = 2, ["app"] = "2.0.0", ["exportedAt"] = DateTimeOffset.UtcNow.ToString("O"),
                ["settings"] = false, ["usage"] = false, ["clipboard"] = true, ["clipboardEntries"] = 1, ["clipboardImages"] = 0
            }.ToJsonString());
            PutZip("clipboard/history.json", File.ReadAllText(oldIndexPath));
        }
        await dstTransfer.StageImportAsync(oldZipPath, new DataImportOptions(false, false, true, DataImportMode.Merge), null, default);
        StorageRecovery.RecoverAll(dstDir);
        Check(dstTransfer.LastImport?.Error == null, "导入旧版导出包不报错");
        Check(new ClipboardStorage().Load(Path.Combine(dstDir, "clipboard", "history.json")).Length == 2, "旧版导出包合并成功");
    }

    static List<StoredClip> GenerateSyntheticHistory(int count, int seed)
    {
        var rng = new Random(seed);
        const string alphaNum = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        const string urlSafe = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-";
        string Rand(string chars, int len)
        {
            var sb = new StringBuilder(len);
            for (int i = 0; i < len; i++) sb.Append(chars[rng.Next(chars.Length)]);
            return sb.ToString();
        }

        var items = new List<StoredClip>(count);
        var baseTime = DateTimeOffset.UtcNow;
        for (int i = 0; i < count; i++)
        {
            string id = Guid.NewGuid().ToString("N");
            string text;
            if (i % 50 == 0)
            {
                text = (i / 50 % 4) switch
                {
                    0 => $"OPENAI_API_KEY=sk-proj-{Rand(urlSafe, 36)}",
                    1 => $"ghp_{Rand(alphaNum, 36)}",
                    2 => $"postgres://svc:{Rand(alphaNum, 16)}@db.example.test:5432/app",
                    _ => $"AIza{Rand(urlSafe, 35)}"
                };
            }
            else
            {
                text = (i % 5) switch
                {
                    0 => $"会议纪要 #{i}：讨论下周版本排期与测试方案，涉及模块 {i % 17}，暂无阻塞项。",
                    1 => $"https://docs.example.test/articles/2026/12/report-{i}?page={i % 20}&sort=desc",
                    2 => $"public sealed class Handler{i} {{ public int Run() => {i}; }}",
                    3 => $"C:\\Users\\你\\Documents\\Notes\\note_{i:D5}.md",
                    _ => $"commit {i:x8}{i * 31:x8}{i * 131:x8}{i * 997:x8}{i * 17:x8}"
                };
            }
            var entry = new ClipEntry(id, ClipboardClassifier.Classify(text), text, null, null, null, null,
                i % 2 == 0 ? "Microsoft Edge" : "VS Code", null, baseTime.AddSeconds(-i), i < 5);
            items.Add(new StoredClip(entry, "t:" + id));
        }
        return items;
    }

    static async Task TestBackfill5000AndResume()
    {
        string root = TestResults.NewDirectory("200-scan5k-");
        var settings = new SettingsStore(root, Defaults());
        settings.Save(Defaults() with { Clipboard = Defaults().Clipboard with { Limit = 5000 } });

        var seeded = GenerateSyntheticHistory(5000, seed: 5000);
        int expectedKeys = 5000 / 50; // 100 条

        using var history = new ClipboardHistory(settings, new FakeSource(), new FakeWriter(), new FakeImages());
        await history.Ready;
        history.SeedEntriesForTest(seeded);

        // 1. 兜底当场识别（未开补扫时）
        string targetId = seeded[0].Entry.Id;
        using var scanner = new ClipboardSensitiveScanner(history, settings, batchSize: 200, persistIntervalMs: 2000, batchYieldMs: 1);
        var immediate = scanner.EnsureEvaluated(targetId)!;
        Check(immediate.Sensitivity is { Sensitive: true, Kind: "openai", Version: SensitiveDetector.CurrentVersion },
            "12.2#12 补扫前当场识别兜底生效");

        // 2. 中途停用再启用续扫（6.6、12.2#12）
        var progressReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scanner.Changed += (_, _) =>
        {
            if (scanner.State.Status == SensitiveScanStatus.Running && scanner.State.Scanned >= 600)
                progressReached.TrySetResult();
        };

        var snapLatencies = new List<double>();
        scanner.Start();
        // 补扫期间反复读取 Snapshot 模拟打开剪贴板面板
        var snapTask = Task.Run(async () =>
        {
            var sw = new Stopwatch();
            for (int i = 0; i < 15; i++)
            {
                sw.Restart();
                var snap = history.Snapshot();
                sw.Stop();
                if (snap.Count == 5000) snapLatencies.Add(sw.Elapsed.TotalMilliseconds);
                await Task.Delay(5);
            }
        });

        await progressReached.Task.WaitAsync(TimeSpan.FromSeconds(15));
        scanner.Stop();
        await snapTask;

        int scannedFirstRound = scanner.State.Scanned;
        int remainingAfterStop = history.CountPendingScan();
        Check(scannedFirstRound >= 600 && remainingAfterStop > 0 && remainingAfterStop < 5000,
            $"中途中断：首轮扫了 {scannedFirstRound}，剩余 {remainingAfterStop}");

        // 再次启用：只扫剩余未扫的条目（Total == remainingAfterStop）
        int secondRoundTotal = -1;
        void CaptureTotal(object? _, EventArgs __)
        {
            if (secondRoundTotal < 0 && scanner.State.Status == SensitiveScanStatus.Running)
                secondRoundTotal = scanner.State.Total;
        }
        scanner.Changed += CaptureTotal;
        scanner.Start();
        await scanner.WaitForIdleAsync(CancellationToken.None);
        scanner.Changed -= CaptureTotal;

        Check(scanner.State.Status == SensitiveScanStatus.Done, $"续扫完成，状态={scanner.State.Status}");
        Check(secondRoundTotal == remainingAfterStop, $"续扫只扫未扫条目：expected={remainingAfterStop}, actual={secondRoundTotal}");
        Check(history.CountPendingScan() == 0, "全部 5000 条已到当前识别版本");

        var finalSnap = history.Snapshot();
        int sensitiveCount = finalSnap.Count(e => e.Sensitivity?.Sensitive == true);
        Check(sensitiveCount == expectedKeys, $"5000 条中敏感条数应为 {expectedKeys}，实际={sensitiveCount}");

        double maxSnapMs = snapLatencies.Count > 0 ? snapLatencies.Max() : 0;
        Console.WriteLine($"SCAN5K firstRound={scannedFirstRound} resumeTotal={secondRoundTotal} sensitive={sensitiveCount}/{expectedKeys} maxPanelSnapshotMs={maxSnapMs:F2}");
    }

    static async Task Benchmark50000Backfill()
    {
        string root = TestResults.NewDirectory("200-bench50k-");
        var settings = new SettingsStore(root, Defaults());
        settings.Save(Defaults() with { Clipboard = Defaults().Clipboard with { Limit = 5000 } });

        var seeded = GenerateSyntheticHistory(50000, seed: 50000);
        int expectedKeys = 50000 / 50; // 1000 条

        // 测量停用状态下构造 scanner 的空闲内存增量（12.4：<= 2 MiB）
        static long SampleWorkingSetBytes()
        {
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            using var p = Process.GetCurrentProcess();
            p.Refresh();
            return p.WorkingSet64;
        }

        // 用不落盘的大容量存储替身，隔离测量纯补扫内存与耗时，另单独测 5000 条带落盘耗时。
        using var history = new ClipboardHistory(settings, new FakeSource(), new FakeWriter(), new FakeImages(), new NoopClipboardStorage());
        await history.Ready;
        history.SeedEntriesForTest(seeded);

        long wsBeforeScanner = SampleWorkingSetBytes();
        using var scanner = new ClipboardSensitiveScanner(history, settings, batchSize: 200, persistIntervalMs: 10_000, batchYieldMs: 1);
        long wsDisabled = SampleWorkingSetBytes();
        double disabledDeltaMiB = (wsDisabled - wsBeforeScanner) / (1024.0 * 1024.0);

        long wsBaseline = wsDisabled;
        long peakWs = wsBaseline;
        using var monitorCts = new CancellationTokenSource();
        var monitorTask = Task.Run(async () =>
        {
            using var proc = Process.GetCurrentProcess();
            while (!monitorCts.IsCancellationRequested)
            {
                proc.Refresh();
                long cur = proc.WorkingSet64;
                if (cur > peakWs) peakWs = cur;
                try { await Task.Delay(20, monitorCts.Token); } catch (OperationCanceledException) { break; }
            }
        });

        long heapBefore = GC.GetTotalMemory(true);
        var sw = Stopwatch.StartNew();
        scanner.Start();
        await scanner.WaitForIdleAsync();
        sw.Stop();
        monitorCts.Cancel();
        await monitorTask;

        long wsAfter = SampleWorkingSetBytes();
        long heapAfter = GC.GetTotalMemory(true);
        double peakDeltaMiB = (peakWs - wsBaseline) / (1024.0 * 1024.0);
        double idleDeltaMiB = (wsAfter - wsBaseline) / (1024.0 * 1024.0);
        double heapDeltaMiB = (heapAfter - heapBefore) / (1024.0 * 1024.0);
        double throughput = 50000.0 / Math.Max(0.001, sw.Elapsed.TotalSeconds);

        Check(scanner.State.Status == SensitiveScanStatus.Done && scanner.State.Scanned == 50000 && scanner.State.Found == expectedKeys,
            $"5万条补扫完成：scanned={scanner.State.Scanned}, found={scanner.State.Found}");
        Check(idleDeltaMiB <= 20.0, $"5万条补扫空闲工作集增量应 <= 20 MiB，实际 {idleDeltaMiB:F2} MiB");
        Check(disabledDeltaMiB <= 2.0, $"停用时工作集增量应 <= 2 MiB，实际 {disabledDeltaMiB:F2} MiB");

        // 另测复制捕获路径开销（1000 次 Capture 调用耗时）
        var capSource = new FakeSource();
        using var capHistory = new ClipboardHistory(settings, capSource, new FakeWriter(), new FakeImages(), new NoopClipboardStorage());
        await capHistory.Ready;
        using var capScanner = new ClipboardSensitiveScanner(capHistory, settings);
        capScanner.Start();
        await capScanner.WaitForIdleAsync();

        var swCap = Stopwatch.StartNew();
        for (int i = 0; i < 1000; i++)
            capSource.Emit(new ClipboardContent(Text: $"OPENAI_API_KEY=sk-proj-CaptureSpeedTest{i:D4}AABBCCDDEEFFGGHH", Program: "code.exe", Source: "VS Code", WindowTitle: ".env"));
        swCap.Stop();
        double avgCaptureUs = swCap.Elapsed.TotalMicroseconds / 1000.0;

        Console.WriteLine($"BENCH50K elapsedMs={sw.ElapsedMilliseconds} throughput={throughput:F0}/s peakDeltaMiB={peakDeltaMiB:F2} idleDeltaMiB={idleDeltaMiB:F2} heapDeltaMiB={heapDeltaMiB:F2} disabledDeltaMiB={disabledDeltaMiB:F2} avgCaptureUs={avgCaptureUs:F1}");
    }

    sealed class FakeImages : IClipboardImages
    {
        public (int Width, int Height) Save(byte[] png, string full, string thumbnail)
        {
            File.WriteAllBytes(full, png);
            File.WriteAllBytes(thumbnail, png);
            return (16, 16);
        }
    }

    sealed class NoopClipboardStorage : IClipboardStorage
    {
        public ClipboardIndex LoadIndex(string index) => new(2, [], []);
        public void SaveIndex(string index, ClipboardIndex state, Action<string> step) { }
    }
}
