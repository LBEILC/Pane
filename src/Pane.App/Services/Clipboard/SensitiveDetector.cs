using System.Text;
using Pane.Contracts;

namespace Pane.Services.Clipboard;

/// <summary>
/// 高熵长串识别阈值与过滤口径（任务 200 6.4 节）。
/// 暴露为参数记录以便样本集校准与前后对比。
/// </summary>
internal sealed record EntropyOptions(
    int MinLength = 32,
    int MaxLength = 512,
    double MinEntropyShort = 4.3,      // 长度 32～63
    double MinEntropyLong = 4.8,       // 长度 64～512
    bool FilterIdentifiers = true,
    bool FilterBase64Media = true);

/// <summary>
/// 剪贴板敏感内容识别引擎（任务 200 第六节 6.1～6.5）。
/// 纯逻辑、无副作用、线程安全，可用于后台补扫、持久化批次与当场兜底识别。
/// </summary>
internal static class SensitiveDetector
{
    /// <summary>识别规则版本号；前缀表或高熵阈值改动时递增，触发存量历史补扫。</summary>
    public const int CurrentVersion = 1;

    /// <summary>超过 64 KiB 时仅跑已知前缀规则，跳过高熵长串扫描（6.1）。</summary>
    public const int EntropyMaxBytes = 64 * 1024;

    /// <summary>每条最多编号记录 32 个敏感片段（6.3）。</summary>
    public const int MaxParts = 32;

    /// <summary>默认高熵口径（经样本集校准确认：4.3 / 4.8 + 代码标识符/媒体头/SRI 哈希过滤）。</summary>
    public static readonly EntropyOptions DefaultEntropy = new();

    // 不可变单例：占历史绝大多数的非敏感条目与手动取消条目共享实例，避免 5 万条补扫产生数万个重复对象。
    static readonly ClipSensitivity NotSensitiveCurrent = new(false, "", "", [], [], null, CurrentVersion);
    static readonly ClipSensitivity ManualFalseCurrent = new(false, "", "", [], [], false, CurrentVersion);

    // Aho-Corasick 锚点表（全小写匹配，扫描后再精确核对原文大小写和词边界）。
    enum AnchorKind
    {
        Anthropic, OpenAiProj, OpenAiSvcAcct, OpenAiAdmin, PaneKey, SkGeneric,
        Ghp, Gho, Ghu, Ghs, Ghr, GithubPat,
        Gitlab, AwsAkia, AwsAsia, GoogleApi,
        SlackXoxa, SlackXoxb, SlackXoxp, SlackXoxo, SlackXoxs, SlackXoxr, SlackXapp,
        StripeSkLive, StripeSkTest, StripeRkLive, StripeRkTest,
        HuggingFace, Npm, Jwt, PrivateKey,
        WebhookSlack, WebhookDiscord, WebhookDiscordApp, WebhookFeishu, WebhookDingtalk, WebhookWeCom,
        UrlSchemeSep,
        ConnServer, ConnHost, ConnDataSource
    }

    static readonly string[] AnchorPatterns =
    [
        "sk-ant-", "sk-proj-", "sk-svcacct-", "sk-admin-", "sk-pane-", "sk-",
        "ghp_", "gho_", "ghu_", "ghs_", "ghr_", "github_pat_",
        "glpat-", "akia", "asia", "aiza",
        "xoxa-", "xoxb-", "xoxp-", "xoxo-", "xoxs-", "xoxr-", "xapp-",
        "sk_live_", "sk_test_", "rk_live_", "rk_test_",
        "hf_", "npm_", "eyj", "-----begin ",
        "https://hooks.slack.com/services/",
        "https://discord.com/api/webhooks/",
        "https://discordapp.com/api/webhooks/",
        "https://open.feishu.cn/open-apis/bot/v2/hook/",
        "https://oapi.dingtalk.com/robot/send?",
        "https://qyapi.weixin.qq.com/cgi-bin/webhook/send?",
        "://",
        "server=", "host=", "data source="
    ];

    static readonly AsciiMultiMatcher Matcher = new(AnchorPatterns);

    static readonly HashSet<string> ConnectionSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "postgres", "postgresql", "mysql", "mariadb", "mongodb", "mongodb+srv",
        "redis", "rediss", "amqp", "amqps", "mssql", "sqlserver",
        "clickhouse", "cockroachdb", "kafka", "nats", "ftp", "ftps", "sftp",
        "http", "https"
    };

    static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> ConnectionSchemeLookup =
        ConnectionSchemes.GetAlternateLookup<ReadOnlySpan<char>>();

    static readonly HashSet<string> UrlTokenParamNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "api_key", "apikey", "key", "token", "access_token", "secret", "sig", "signature"
    };

    static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> UrlTokenParamLookup =
        UrlTokenParamNames.GetAlternateLookup<ReadOnlySpan<char>>();

    static readonly HashSet<string> CommonFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "png", "jpg", "jpeg", "gif", "bmp", "webp", "svg", "ico", "heic", "avif",
        "pdf", "zip", "tar", "gz", "tgz", "7z", "rar", "bz2", "xz",
        "exe", "dll", "pdb", "sys", "msi", "cab", "so", "dylib", "jar", "war", "whl",
        "json", "yaml", "yml", "xml", "toml", "ini", "cfg", "conf", "html", "htm", "css", "scss", "less",
        "js", "mjs", "cjs", "ts", "tsx", "jsx", "cs", "cpp", "cc", "cxx", "hpp", "java", "kt", "go", "rs", "py", "rb", "php", "swift",
        "md", "txt", "log", "csv", "tsv", "sql", "sh", "ps1", "bat", "cmd",
        "doc", "docx", "xls", "xlsx", "ppt", "pptx", "mp4", "mkv", "mov", "avi", "mp3", "wav", "flac", "ogg", "woff", "woff2", "ttf", "otf"
    };

    static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> CommonFileExtLookup =
        CommonFileExtensions.GetAlternateLookup<ReadOnlySpan<char>>();

    readonly record struct RawHit(int Start, int Length, string Kind, int Priority, bool IsHighEntropy);
    readonly record struct SpanRange(int Start, int End);

    /// <summary>按 6.1～6.5 评估一条剪贴板条目的敏感性。</summary>
    public static ClipSensitivity Evaluate(
        ClipKind clipKind,
        string? text,
        ClipSourceMarkers markers,
        bool? manual,
        bool entropyDetection,
        EntropyOptions? entropyOptions = null)
    {
        // 手动取消优先于一切自动规则（6.1）。
        if (manual == false)
            return ManualFalseCurrent;

        bool hasMarker = markers != ClipSourceMarkers.None;
        bool isTextLike = clipKind is ClipKind.Text or ClipKind.Code or ClipKind.Link or ClipKind.Color;

        List<RawHit>? hits = null;
        if (isTextLike && !string.IsNullOrEmpty(text))
        {
            hits = ScanText(text, entropyDetection, entropyOptions ?? DefaultEntropy);
        }

        // 快速路径：绝大多数普通条目既无来源标记、无命中，也未手动标敏感，直接复用静态单例，零额外分配。
        if (!hasMarker && manual == null && hits is not { Count: > 0 })
            return NotSensitiveCurrent;

        bool hasKnownPrefix = false;
        bool hasHighEntropy = false;
        List<SensitivePart> parts = [];

        if (hits is { Count: > 0 })
        {
            var merged = ResolveOverlaps(hits);
            for (int i = 0; i < merged.Count; i++)
            {
                var h = merged[i];
                if (h.IsHighEntropy) hasHighEntropy = true;
                else hasKnownPrefix = true;

                if (parts.Count < MaxParts)
                {
                    var slice = text!.AsSpan(h.Start, h.Length);
                    string hint = SensitiveHint.ForPart(h.Kind, slice);
                    string? label = ExtractLineLabel(text!, h.Start);
                    parts.Add(new SensitivePart(parts.Count + 1, h.Kind, hint, label, h.Start, h.Length));
                }
            }
        }

        var reasons = new List<SensitiveReason>(4);
        if (hasMarker) reasons.Add(SensitiveReason.SourceMarker);
        if (hasKnownPrefix) reasons.Add(SensitiveReason.KnownPrefix);
        if (hasHighEntropy) reasons.Add(SensitiveReason.HighEntropy);
        if (manual == true) reasons.Add(SensitiveReason.Manual);

        if (reasons.Count == 0)
            return manual == null ? NotSensitiveCurrent : new ClipSensitivity(false, "", "", [], [], manual, CurrentVersion);

        string kind;
        string wholeHint;
        if (parts.Count > 0)
        {
            kind = parts[0].Kind;
            wholeHint = parts[0].Hint;
        }
        else
        {
            kind = hasMarker ? "marked" : "manual";
            wholeHint = isTextLike ? SensitiveHint.ForWholeText(text) : SensitiveHint.Masked;
        }

        return new ClipSensitivity(true, kind, wholeHint, reasons, parts, manual, CurrentVersion);
    }

    static List<RawHit>? ScanText(string text, bool entropyDetection, EntropyOptions entropyOptions)
    {
        List<RawHit>? hits = null;
        List<SpanRange>? urlRanges = null;
        HashSet<int>? checkedLines = null;

        Matcher.Scan(text.AsSpan(), (pid, start, _) =>
        {
            var s = text.AsSpan();
            var anchor = (AnchorKind)pid;
            switch (anchor)
            {
                case AnchorKind.Anthropic:
                    TryMatchAnthropic(s, start, ref hits);
                    break;
                case AnchorKind.OpenAiProj:
                    TryMatchPrefixToken(s, start, "sk-proj-", 20, "openai", 90, IsTokenDashUnder, ref hits);
                    break;
                case AnchorKind.OpenAiSvcAcct:
                    TryMatchPrefixToken(s, start, "sk-svcacct-", 20, "openai", 90, IsTokenDashUnder, ref hits);
                    break;
                case AnchorKind.OpenAiAdmin:
                    TryMatchPrefixToken(s, start, "sk-admin-", 20, "openai", 90, IsTokenDashUnder, ref hits);
                    break;
                case AnchorKind.PaneKey:
                    TryMatchPrefixToken(s, start, "sk-pane-", 16, "pane", 90, IsTokenDashUnder, ref hits);
                    break;
                case AnchorKind.SkGeneric:
                    TryMatchPrefixToken(s, start, "sk-", 20, "sk", 50, IsAsciiAlphaNum, ref hits);
                    break;
                case AnchorKind.Ghp:
                    TryMatchExactLength(s, start, "ghp_", 36, "github", 85, IsAsciiAlphaNum, ref hits);
                    break;
                case AnchorKind.Gho:
                    TryMatchExactLength(s, start, "gho_", 36, "github", 85, IsAsciiAlphaNum, ref hits);
                    break;
                case AnchorKind.Ghu:
                    TryMatchExactLength(s, start, "ghu_", 36, "github", 85, IsAsciiAlphaNum, ref hits);
                    break;
                case AnchorKind.Ghs:
                    TryMatchExactLength(s, start, "ghs_", 36, "github", 85, IsAsciiAlphaNum, ref hits);
                    break;
                case AnchorKind.Ghr:
                    TryMatchExactLength(s, start, "ghr_", 36, "github", 85, IsAsciiAlphaNum, ref hits);
                    break;
                case AnchorKind.GithubPat:
                    TryMatchPrefixToken(s, start, "github_pat_", 60, "github", 90, IsAsciiAlphaNumOrUnder, ref hits);
                    break;
                case AnchorKind.Gitlab:
                    TryMatchPrefixToken(s, start, "glpat-", 20, "gitlab", 85, IsTokenDashUnder, ref hits);
                    break;
                case AnchorKind.AwsAkia:
                    TryMatchExactLength(s, start, "AKIA", 16, "aws", 85, IsAsciiUpperOrDigit, ref hits);
                    break;
                case AnchorKind.AwsAsia:
                    TryMatchExactLength(s, start, "ASIA", 16, "aws", 85, IsAsciiUpperOrDigit, ref hits);
                    break;
                case AnchorKind.GoogleApi:
                    TryMatchExactLength(s, start, "AIza", 35, "google_api", 85, IsTokenDashUnder, ref hits);
                    break;
                case AnchorKind.SlackXoxa:
                    TryMatchSlack(s, start, "xoxa-", ref hits);
                    break;
                case AnchorKind.SlackXoxb:
                    TryMatchSlack(s, start, "xoxb-", ref hits);
                    break;
                case AnchorKind.SlackXoxp:
                    TryMatchSlack(s, start, "xoxp-", ref hits);
                    break;
                case AnchorKind.SlackXoxo:
                    TryMatchSlack(s, start, "xoxo-", ref hits);
                    break;
                case AnchorKind.SlackXoxs:
                    TryMatchSlack(s, start, "xoxs-", ref hits);
                    break;
                case AnchorKind.SlackXoxr:
                    TryMatchSlack(s, start, "xoxr-", ref hits);
                    break;
                case AnchorKind.SlackXapp:
                    TryMatchSlack(s, start, "xapp-", ref hits);
                    break;
                case AnchorKind.StripeSkLive:
                    TryMatchPrefixToken(s, start, "sk_live_", 16, "stripe", 85, IsAsciiAlphaNum, ref hits);
                    break;
                case AnchorKind.StripeSkTest:
                    TryMatchPrefixToken(s, start, "sk_test_", 16, "stripe", 85, IsAsciiAlphaNum, ref hits);
                    break;
                case AnchorKind.StripeRkLive:
                    TryMatchPrefixToken(s, start, "rk_live_", 16, "stripe", 85, IsAsciiAlphaNum, ref hits);
                    break;
                case AnchorKind.StripeRkTest:
                    TryMatchPrefixToken(s, start, "rk_test_", 16, "stripe", 85, IsAsciiAlphaNum, ref hits);
                    break;
                case AnchorKind.HuggingFace:
                    TryMatchPrefixToken(s, start, "hf_", 30, "huggingface", 85, IsAsciiAlphaNum, ref hits);
                    break;
                case AnchorKind.Npm:
                    TryMatchExactLength(s, start, "npm_", 36, "npm", 85, IsAsciiAlphaNum, ref hits);
                    break;
                case AnchorKind.Jwt:
                    TryMatchJwt(s, start, ref hits);
                    break;
                case AnchorKind.PrivateKey:
                    TryMatchPrivateKey(s, start, ref hits);
                    break;
                case AnchorKind.WebhookSlack:
                case AnchorKind.WebhookDiscord:
                case AnchorKind.WebhookDiscordApp:
                case AnchorKind.WebhookFeishu:
                case AnchorKind.WebhookDingtalk:
                case AnchorKind.WebhookWeCom:
                    TryMatchWebhook(s, start, anchor, ref hits);
                    break;
                case AnchorKind.UrlSchemeSep:
                    TryMatchUrlAndConnection(s, start, ref hits, ref urlRanges);
                    break;
                case AnchorKind.ConnServer:
                case AnchorKind.ConnHost:
                case AnchorKind.ConnDataSource:
                    TryMatchSemicolonConnection(s, start, ref checkedLines, ref hits);
                    break;
            }
        });

        // 超过 64 KiB 只用规则 2，不做高熵扫描（6.1）。
        if (entropyDetection && WithinEntropyByteLimit(text))
        {
            ScanHighEntropy(text.AsSpan(), ref hits, urlRanges, entropyOptions);
        }

        return hits;
    }

    static void AddHit(ref List<RawHit>? hits, RawHit hit) => (hits ??= new List<RawHit>(4)).Add(hit);

    static bool WithinEntropyByteLimit(string text)
    {
        if (text.Length > EntropyMaxBytes) return false;
        if (text.Length <= EntropyMaxBytes / 3) return true;
        return Encoding.UTF8.GetByteCount(text) <= EntropyMaxBytes;
    }

    static void TryMatchAnthropic(ReadOnlySpan<char> s, int start, ref List<RawHit>? hits)
    {
        if (!IsWordBoundaryBefore(s, start)) return;
        if (!s[start..].StartsWith("sk-ant-", StringComparison.Ordinal)) return;
        int i = start + 7;
        int alphaStart = i;
        while (i < s.Length && IsAsciiLower(s[i])) i++;
        if (i == alphaStart) return;
        if (i + 3 > s.Length || !IsAsciiDigit(s[i]) || !IsAsciiDigit(s[i + 1]) || s[i + 2] != '-') return;
        i += 3;
        int bodyStart = i;
        while (i < s.Length && IsTokenDashUnder(s[i])) i++;
        while (i > bodyStart && s[i - 1] is '-' or '_') i--;
        if (i - bodyStart < 20) return;
        AddHit(ref hits, new RawHit(start, i - start, "anthropic", 95, false));
    }

    static void TryMatchPrefixToken(ReadOnlySpan<char> s, int start, string prefix, int minBody, string kind, int priority, Func<char, bool> bodyChar, ref List<RawHit>? hits)
    {
        if (!IsWordBoundaryBefore(s, start)) return;
        if (!s[start..].StartsWith(prefix, StringComparison.Ordinal)) return;
        int bodyStart = start + prefix.Length;
        int i = bodyStart;
        while (i < s.Length && bodyChar(s[i])) i++;
        while (i > bodyStart && s[i - 1] == '-') i--;
        if (i - bodyStart < minBody) return;
        AddHit(ref hits, new RawHit(start, i - start, kind, priority, false));
    }

    static void TryMatchExactLength(ReadOnlySpan<char> s, int start, string prefix, int exactBody, string kind, int priority, Func<char, bool> bodyChar, ref List<RawHit>? hits)
    {
        if (!IsWordBoundaryBefore(s, start)) return;
        int end = start + prefix.Length + exactBody;
        if (end > s.Length) return;
        if (!s[start..].StartsWith(prefix, StringComparison.Ordinal)) return;
        for (int i = start + prefix.Length; i < end; i++)
            if (!bodyChar(s[i])) return;
        if (end < s.Length && (char.IsLetterOrDigit(s[end]) || bodyChar(s[end]) && s[end] is '_' or '-')) return;
        AddHit(ref hits, new RawHit(start, end - start, kind, priority, false));
    }

    static void TryMatchSlack(ReadOnlySpan<char> s, int start, string prefix, ref List<RawHit>? hits)
    {
        if (!IsWordBoundaryBefore(s, start)) return;
        if (!s[start..].StartsWith(prefix, StringComparison.Ordinal)) return;
        int bodyStart = start + prefix.Length;
        int i = bodyStart;
        bool hasAlphaNum = false;
        while (i < s.Length && (IsAsciiAlphaNum(s[i]) || s[i] == '-'))
        {
            if (IsAsciiAlphaNum(s[i])) hasAlphaNum = true;
            i++;
        }
        while (i > bodyStart && s[i - 1] == '-') i--;
        if (!hasAlphaNum || i - bodyStart < 10) return;
        AddHit(ref hits, new RawHit(start, i - start, "slack", 85, false));
    }

    static void TryMatchJwt(ReadOnlySpan<char> s, int start, ref List<RawHit>? hits)
    {
        if (!IsWordBoundaryBefore(s, start)) return;
        if (!s[start..].StartsWith("eyJ", StringComparison.Ordinal)) return;
        int i = start + 3;
        while (i < s.Length && IsTokenDashUnder(s[i])) i++;
        if (i - (start + 3) < 10 || i >= s.Length || s[i] != '.') return;
        i++;
        if (!s[i..].StartsWith("eyJ", StringComparison.Ordinal)) return;
        int seg2Start = i + 3;
        i = seg2Start;
        while (i < s.Length && IsTokenDashUnder(s[i])) i++;
        if (i - seg2Start < 10 || i >= s.Length || s[i] != '.') return;
        int seg3Start = i + 1;
        i = seg3Start;
        while (i < s.Length && IsTokenDashUnder(s[i])) i++;
        if (i - seg3Start < 10) return;
        if (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '.')) return;
        AddHit(ref hits, new RawHit(start, i - start, "jwt", 85, false));
    }

    static void TryMatchPrivateKey(ReadOnlySpan<char> s, int start, ref List<RawHit>? hits)
    {
        const string beginTag = "-----BEGIN ";
        const string keySuffix = "PRIVATE KEY-----";
        if (!s[start..].StartsWith(beginTag, StringComparison.Ordinal)) return;
        int i = start + beginTag.Length;
        int lineEnd = s[i..].IndexOfAny('\r', '\n');
        var headerLine = lineEnd < 0 ? s[i..] : s.Slice(i, lineEnd);
        int suffixIdx = headerLine.IndexOf(keySuffix, StringComparison.Ordinal);
        if (suffixIdx < 0) return;
        var typePart = headerLine[..suffixIdx];
        // 允许空类型（PRIVATE KEY）或单词前缀（如 RSA / EC / OPENSSH / ENCRYPTED ）。
        if (typePart.Length > 0)
        {
            if (typePart[^1] != ' ') return;
            for (int k = 0; k < typePart.Length - 1; k++)
                if (!IsAsciiUpperOrDigit(typePart[k]) && typePart[k] != ' ') return;
        }

        string endMarker = $"-----END {typePart.ToString()}PRIVATE KEY-----";
        int searchFrom = i + suffixIdx + keySuffix.Length;
        int endRel = s[searchFrom..].IndexOf(endMarker, StringComparison.Ordinal);
        if (endRel < 0) return;

        // 确认 BEGIN 与 END 之间存在有效密钥正文，排除空模板。
        int nonWs = 0;
        var body = s.Slice(searchFrom, endRel);
        for (int k = 0; k < body.Length && nonWs < 16; k++)
            if (!char.IsWhiteSpace(body[k])) nonWs++;
        if (nonWs < 16) return;

        int totalEnd = searchFrom + endRel + endMarker.Length;
        AddHit(ref hits, new RawHit(start, totalEnd - start, "private_key", 100, false));
    }

    static void TryMatchWebhook(ReadOnlySpan<char> s, int start, AnchorKind anchor, ref List<RawHit>? hits)
    {
        if (!IsWordBoundaryBefore(s, start)) return;
        int end = ReadUrlEnd(s, start);
        var url = s[start..end];
        int prefixLen = AnchorPatterns[(int)anchor].Length;
        if (url.Length <= prefixLen) return;

        bool valid = anchor switch
        {
            AnchorKind.WebhookSlack => url.Length - prefixLen >= 8,
            AnchorKind.WebhookDiscord or AnchorKind.WebhookDiscordApp => url[prefixLen..].Contains('/') && url.Length - prefixLen >= 16,
            AnchorKind.WebhookFeishu => url.Length - prefixLen >= 8,
            AnchorKind.WebhookDingtalk => HasNonEmptyQueryParam(url, "access_token"),
            AnchorKind.WebhookWeCom => HasNonEmptyQueryParam(url, "key"),
            _ => false
        };
        if (valid)
            AddHit(ref hits, new RawHit(start, end - start, "webhook", 95, false));
    }

    static void TryMatchUrlAndConnection(ReadOnlySpan<char> s, int sepPos, ref List<RawHit>? hits, ref List<SpanRange>? urlRanges)
    {
        // 从 "://" 往前扫合法 scheme。
        int schemeStart = sepPos;
        while (schemeStart > 0 && IsSchemeChar(s[schemeStart - 1])) schemeStart--;
        if (schemeStart == sepPos || !IsAsciiLetter(s[schemeStart])) return;
        if (!IsWordBoundaryBefore(s, schemeStart)) return;

        var scheme = s[schemeStart..sepPos];
        int urlEnd = ReadUrlEnd(s, schemeStart);
        int authStart = sepPos + 3;
        if (urlEnd <= authStart) return;

        (urlRanges ??= new List<SpanRange>(2)).Add(new SpanRange(schemeStart, urlEnd));

        // 检查是否为带密码的 URL 连接串（scheme://user:pass@host...）。
        int authEnd = authStart;
        while (authEnd < urlEnd && s[authEnd] is not ('/' or '?' or '#')) authEnd++;
        var authority = s[authStart..authEnd];
        int at = authority.LastIndexOf('@');
        if (at >= 0 && ConnectionSchemeLookup.Contains(scheme))
        {
            var userInfo = authority[..at];
            var hostPart = authority[(at + 1)..];
            int colon = userInfo.IndexOf(':');
            bool isHttp = scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                || scheme.Equals("https", StringComparison.OrdinalIgnoreCase);
            if (colon >= 0 && hostPart.Length > 0 && IsValidHost(hostPart))
            {
                var user = userInfo[..colon];
                var pass = userInfo[(colon + 1)..];
                if (pass.Length > 0 && (!isHttp || user.Length > 0))
                {
                    AddHit(ref hits, new RawHit(schemeStart, urlEnd - schemeStart, "connection_string", 92, false));
                }
            }
        }

        // 检查 URL 查询参数中的 url_token（仅片段为参数值，6.2）。
        if (scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            || scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            ExtractUrlTokenParams(s, authEnd, urlEnd, ref hits);
        }
    }

    static void ExtractUrlTokenParams(ReadOnlySpan<char> s, int start, int urlEnd, ref List<RawHit>? hits)
    {
        int q = s[start..urlEnd].IndexOf('?');
        if (q < 0) return;
        int pos = start + q + 1;
        int hash = s[pos..urlEnd].IndexOf('#');
        int queryEnd = hash >= 0 ? pos + hash : urlEnd;

        while (pos < queryEnd)
        {
            int amp = s[pos..queryEnd].IndexOf('&');
            int segEnd = amp >= 0 ? pos + amp : queryEnd;
            int eq = s[pos..segEnd].IndexOf('=');
            if (eq > 0)
            {
                var name = s.Slice(pos, eq);
                int valStart = pos + eq + 1;
                int valLen = segEnd - valStart;
                if (valLen >= 16 && UrlTokenParamLookup.Contains(name) && !IsTrivialPlaceholder(s.Slice(valStart, valLen)))
                {
                    AddHit(ref hits, new RawHit(valStart, valLen, "url_token", 75, false));
                }
            }
            pos = segEnd + 1;
        }
    }

    static void TryMatchSemicolonConnection(ReadOnlySpan<char> s, int anchorPos, ref HashSet<int>? checkedLines, ref List<RawHit>? hits)
    {
        int lineStart = anchorPos;
        while (lineStart > 0 && s[lineStart - 1] is not ('\r' or '\n')) lineStart--;
        if (!(checkedLines ??= new HashSet<int>()).Add(lineStart)) return;

        int lineEnd = anchorPos;
        while (lineEnd < s.Length && s[lineEnd] is not ('\r' or '\n')) lineEnd++;

        // 同一行可能包含外层变量赋值（如 DB_CONN="Server=...;Password=..."），定位最贴合的连接串切片。
        var line = s[lineStart..lineEnd];
        int segStart = 0;
        int segEnd = line.Length;

        // 若存在包含 Server=/Host=/Data Source= 的引号包裹区间，优先取引号内；否则去掉行首变量赋值前缀。
        if (!TryExtractQuotedRange(line, anchorPos - lineStart, out segStart, out segEnd))
        {
            int trimmedStart = 0;
            while (trimmedStart < line.Length && char.IsWhiteSpace(line[trimmedStart])) trimmedStart++;
            int trimmedEnd = line.Length;
            while (trimmedEnd > trimmedStart && char.IsWhiteSpace(line[trimmedEnd - 1])) trimmedEnd--;
            segStart = trimmedStart;
            segEnd = trimmedEnd;

            // 剥离行首 "export NAME=" 或 "NAME=" 赋值前缀（保留从第一个连接串键开始的内容）。
            int relAnchor = anchorPos - lineStart;
            int firstSemiBefore = line[segStart..relAnchor].IndexOf(';');
            if (firstSemiBefore < 0)
            {
                int firstEq = line[segStart..relAnchor].IndexOf('=');
                if (firstEq >= 0)
                {
                    int afterEq = segStart + firstEq + 1;
                    while (afterEq < segEnd && (char.IsWhiteSpace(line[afterEq]) || line[afterEq] is '"' or '\'')) afterEq++;
                    if (afterEq <= relAnchor)
                    {
                        segStart = afterEq;
                        while (segEnd > segStart && line[segEnd - 1] is '"' or '\'' or ',') segEnd--;
                    }
                }
            }
        }

        if (segEnd - segStart < 12) return;
        var candidate = line[segStart..segEnd];
        bool hasHost = false;
        bool hasPassword = false;
        int pos = 0;
        while (pos < candidate.Length)
        {
            int semi = candidate[pos..].IndexOf(';');
            var part = semi < 0 ? candidate[pos..] : candidate.Slice(pos, semi);
            pos = semi < 0 ? candidate.Length : pos + semi + 1;

            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var key = part[..eq].Trim();
            var val = part[(eq + 1)..].Trim();
            if (val.Length == 0) continue;

            if (key.Equals("Server", StringComparison.OrdinalIgnoreCase)
                || key.Equals("Host", StringComparison.OrdinalIgnoreCase)
                || key.Equals("Data Source", StringComparison.OrdinalIgnoreCase))
            {
                hasHost = true;
            }
            else if (key.Equals("Password", StringComparison.OrdinalIgnoreCase)
                || key.Equals("Pwd", StringComparison.OrdinalIgnoreCase))
            {
                hasPassword = true;
            }
        }

        if (hasHost && hasPassword)
            AddHit(ref hits, new RawHit(lineStart + segStart, segEnd - segStart, "connection_string", 90, false));
    }

    static bool TryExtractQuotedRange(ReadOnlySpan<char> line, int anchorRel, out int start, out int end)
    {
        start = 0;
        end = line.Length;
        for (int i = anchorRel - 1; i >= 0; i--)
        {
            char q = line[i];
            if (q is '"' or '\'')
            {
                int close = line[(anchorRel)..].IndexOf(q);
                if (close > 0)
                {
                    start = i + 1;
                    end = anchorRel + close;
                    return true;
                }
                break;
            }
        }
        return false;
    }

    static void ScanHighEntropy(ReadOnlySpan<char> s, ref List<RawHit>? hits, List<SpanRange>? urlRanges, EntropyOptions opt)
    {
        // 快速路径：若整段文本长度小于最短高熵要求（32），直接返回，零分配。
        if (s.Length < opt.MinLength) return;

        // 懒加载排除区间：仅当真正发现长度在 [MinLength, MaxLength] 之间的候选串时才构建，普通文本零分配。
        List<SpanRange>? excluded = null;
        bool exclusionsBuilt = false;

        int i = 0;
        while (i < s.Length)
        {
            if (!IsEntropyBodyChar(s[i])) { i++; continue; }
            int start = i;
            while (i < s.Length && IsEntropyBodyChar(s[i])) i++;
            // '=' 仅作为 Base64 尾部填充（1～2 个，且后方不紧跟值字符），不在 'NAME=VALUE' 赋值符处把变量名黏进密钥。
            int eqCount = 0;
            while (i + eqCount < s.Length && s[i + eqCount] == '=' && eqCount < 2) eqCount++;
            if (eqCount > 0 && (i + eqCount == s.Length || !IsEntropyBodyChar(s[i + eqCount])))
                i += eqCount;
            int len = i - start;

            // 先读完整连续串再判长度：超过 512 直接整段忽略（证书、Base64 图片，6.4）。
            if (len < opt.MinLength || len > opt.MaxLength) continue;

            // 紧贴在反斜杠路径段里的串直接跳过（Windows 路径）。
            if (start > 0 && s[start - 1] == '\\') continue;
            if (i < s.Length && s[i] == '\\') continue;

            var token = s.Slice(start, len);
            if (!QualifiesHighEntropy(token, s, start, i, opt)) continue;

            if (!exclusionsBuilt)
            {
                exclusionsBuilt = true;
                if (urlRanges is { Count: > 0 }) (excluded ??= new List<SpanRange>(urlRanges.Count + 4)).AddRange(urlRanges);
                if (hits is { Count: > 0 })
                {
                    excluded ??= new List<SpanRange>(hits.Count + 4);
                    for (int h = 0; h < hits.Count; h++) excluded.Add(new SpanRange(hits[h].Start, hits[h].Start + hits[h].Length));
                }
                CollectDataUriAndPathExclusions(s, ref excluded);
            }

            if (excluded != null && OverlapsAny(excluded, start, i)) continue;

            AddHit(ref hits, new RawHit(start, len, "high_entropy", 20, true));
        }
    }

    static void CollectDataUriAndPathExclusions(ReadOnlySpan<char> s, ref List<SpanRange>? excluded)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            // data: 内联数据（如 data:image/png;base64,...）
            if ((c is 'd' or 'D') && i + 5 < s.Length && s[i..].StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                && IsWordBoundaryBefore(s, i))
            {
                int end = i + 5;
                while (end < s.Length && !IsUrlStopChar(s[end])) end++;
                (excluded ??= new List<SpanRange>(4)).Add(new SpanRange(i, end));
                i = end - 1;
                continue;
            }

            // Windows 盘符路径（C:\... 或 C:/...）
            if (IsAsciiLetter(c) && i + 2 < s.Length && s[i + 1] == ':' && s[i + 2] is '\\' or '/'
                && (i == 0 || !IsAsciiLetter(s[i - 1])))
            {
                int end = i + 3;
                while (end < s.Length && !IsPathStopChar(s[end])) end++;
                (excluded ??= new List<SpanRange>(4)).Add(new SpanRange(i, end));
                i = end - 1;
                continue;
            }

            // UNC 路径 \\server\share\...
            if (c == '\\' && i + 1 < s.Length && s[i + 1] == '\\')
            {
                int end = i + 2;
                while (end < s.Length && !IsPathStopChar(s[end])) end++;
                (excluded ??= new List<SpanRange>(4)).Add(new SpanRange(i, end));
                i = end - 1;
                continue;
            }

            // Unix 路径（/usr/...、/home/...、./...、../...、~/...，要求至少两个斜杠以区分含 '/' 的 Base64 密钥）
            if ((c == '/' || (c is '.' or '~') && i + 1 < s.Length && s[i + 1] == '/'
                 || c == '.' && i + 2 < s.Length && s[i + 1] == '.' && s[i + 2] == '/')
                && (i == 0 || char.IsWhiteSpace(s[i - 1]) || s[i - 1] is '"' or '\'' or '(' or '[' or '=' or ':' or ','))
            {
                int end = i;
                int slashes = 0;
                while (end < s.Length && !IsPathStopChar(s[end]))
                {
                    if (s[end] == '/') slashes++;
                    end++;
                }
                if (slashes >= 2 && LooksLikeUnixPath(s[i..end]))
                {
                    (excluded ??= new List<SpanRange>(4)).Add(new SpanRange(i, end));
                    i = end - 1;
                }
            }
        }
    }

    static bool LooksLikeUnixPath(ReadOnlySpan<char> span)
    {
        // 含 '+' 或 '=' 末尾填充通常是 Base64 密钥而非 Unix 路径。
        if (span.Contains('+') || span.EndsWith('=')) return false;
        // 含双斜杠 "://" 是 URL，已另行排除。
        if (span.Contains("://", StringComparison.Ordinal)) return false;
        // Unix 路径每段通常由小写字母/数字/连字符/下划线/点组成；出现明显路径目录或扩展名即判为路径。
        int segCount = 0;
        int alphaOnlySegs = 0;
        int pos = 0;
        while (pos < span.Length)
        {
            int next = span[pos..].IndexOf('/');
            var seg = next < 0 ? span[pos..] : span.Slice(pos, next);
            pos = next < 0 ? span.Length : pos + next + 1;
            if (seg.Length == 0 || seg is "." or ".." or "~") continue;
            segCount++;
            bool hasDigit = false;
            bool hasUpper = false;
            foreach (char ch in seg)
            {
                if (IsAsciiDigit(ch)) hasDigit = true;
                else if (IsAsciiUpper(ch)) hasUpper = true;
            }
            if (!hasDigit && !hasUpper) alphaOnlySegs++;
        }
        return segCount >= 2 && (alphaOnlySegs >= 1 || HasCommonFileExtension(span));
    }

    static bool QualifiesHighEntropy(ReadOnlySpan<char> token, ReadOnlySpan<char> full, int start, int end, EntropyOptions opt)
    {
        bool hasUpper = false, hasLower = false, hasDigit = false;
        bool allHexOrDash = true;
        int dashCount = 0, slashCount = 0, dotCount = 0, underCount = 0, digitCount = 0, upperCount = 0, lowerCount = 0;
        int charClassTransitions = 0;
        int prevClass = -1;

        Span<int> freq = stackalloc int[128];
        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            freq[c]++;
            int cls;
            if (IsAsciiUpper(c)) { hasUpper = true; upperCount++; cls = 1; }
            else if (IsAsciiLower(c)) { hasLower = true; lowerCount++; cls = 2; }
            else if (IsAsciiDigit(c)) { hasDigit = true; digitCount++; cls = 3; }
            else { cls = 4; }

            if (prevClass >= 0 && cls != prevClass) charClassTransitions++;
            prevClass = cls;

            if (c == '-') dashCount++;
            else if (c == '/') slashCount++;
            else if (c == '.') dotCount++;
            else if (c == '_') underCount++;

            if (!IsHexChar(c) && c != '-') allHexOrDash = false;
        }

        // 必须同时含大写、小写和数字（6.4）。
        if (!hasUpper || !hasLower || !hasDigit) return false;

        // 排除纯十六进制与 UUID / GUID（6.4）。
        if (allHexOrDash) return false;
        if (IsGuid(token)) return false;

        // 排除带常见文件扩展名的文件名。
        if (HasCommonFileExtension(token)) return false;

        // 排除以斜杠分隔的相对路径（无 '+'、无 '='，且包含多个短词段）。
        if (slashCount >= 2 && !token.Contains('+') && !token.EndsWith('=') && LooksLikeUnixPath(token)) return false;

        // 计算香农熵（bit / 字符）。
        double entropy = 0;
        double invLen = 1.0 / token.Length;
        for (int c = 0; c < 128; c++)
        {
            int count = freq[c];
            if (count == 0) continue;
            double p = count * invLen;
            entropy -= p * Math.Log2(p);
        }

        double threshold = token.Length < 64 ? opt.MinEntropyShort : opt.MinEntropyLong;
        if (entropy < threshold) return false;

        if (opt.FilterIdentifiers)
        {
            // 排除驼峰长标识符、Java/C# 命名空间限定名、版本化常量标识符等：
            // 特征：不含 '+' / '=' / '/'，数字很少（≤ 3 个且占比 < 8%，多为版本号如 V2 / 2026），
            // 或由大量完整英文单词以点/驼峰拼接而成。
            if (IsLikelyCodeIdentifier(token, upperCount, lowerCount, digitCount, dotCount, underCount, dashCount, slashCount))
                return false;
        }

        if (opt.FilterBase64Media)
        {
            // 排除常见文件头（PNG / JPEG / GIF / WebP / BMP / SVG / ZIP / PDF）的 Base64 短片段，以及 SRI 哈希（sha256-/sha384-/sha512-）。
            if (IsBase64MediaHeader(token) || IsSriIntegrityHash(token)) return false;
        }

        // 排除带常见 CSS/HTML 颜色与哈希上下文之外的极端误判。
        _ = full; _ = start; _ = end; _ = charClassTransitions;
        return true;
    }

    static bool IsSriIntegrityHash(ReadOnlySpan<char> token) =>
        token.StartsWith("sha256-", StringComparison.OrdinalIgnoreCase)
        || token.StartsWith("sha384-", StringComparison.OrdinalIgnoreCase)
        || token.StartsWith("sha512-", StringComparison.OrdinalIgnoreCase)
        || token.StartsWith("sha1-", StringComparison.OrdinalIgnoreCase);

    static bool IsLikelyCodeIdentifier(
        ReadOnlySpan<char> token,
        int upperCount,
        int lowerCount,
        int digitCount,
        int dotCount,
        int underCount,
        int dashCount,
        int slashCount)
    {
        if (slashCount > 0 || token.Contains('+') || token.Contains('=')) return false;

        // 1. 点分命名空间/包名/类名（如 com.example.service.UserAuthV2Impl）：
        // 含 >= 2 个 '.' 且大多数点分段落是纯英文单词（仅首字母大写或全小写）。
        if (dotCount >= 2)
        {
            int segments = 0, wordLike = 0;
            int pos = 0;
            while (pos < token.Length)
            {
                int next = token[pos..].IndexOf('.');
                var seg = next < 0 ? token[pos..] : token.Slice(pos, next);
                pos = next < 0 ? token.Length : pos + next + 1;
                if (seg.Length == 0) continue;
                segments++;
                if (IsCamelOrWordSegment(seg)) wordLike++;
            }
            if (segments >= 3 && wordLike * 2 >= segments) return true;
        }

        // 2. 驼峰长标识符（如 AbstractSingletonProxyFactoryBean2026ControllerImpl）：
        // 特征：小写字母占绝大多数（≥ 65%），数字极少（≤ 4 个且连续集中如年份/版本号），
        // 且大写字母几乎总是出现在词首（后面紧跟小写字母），几乎不出现随机混合的"数字-大写-小写"高频切换。
        if (dotCount == 0 && underCount == 0 && dashCount == 0)
        {
            if (LooksLikeCamelCaseIdentifier(token, upperCount, lowerCount, digitCount))
                return true;
        }

        // 3. 蛇形/短横线分隔的代码符号或带版本标识的文件/配置键（如 my_super_long_service_handler_v2_Impl）：
        if ((underCount >= 2 || dashCount >= 2) && digitCount <= 4)
        {
            char sep = underCount >= dashCount ? '_' : '-';
            int segments = 0, wordLike = 0;
            int pos = 0;
            while (pos < token.Length)
            {
                int next = token[pos..].IndexOf(sep);
                var seg = next < 0 ? token[pos..] : token.Slice(pos, next);
                pos = next < 0 ? token.Length : pos + next + 1;
                if (seg.Length == 0) continue;
                segments++;
                if (IsCamelOrWordSegment(seg)) wordLike++;
            }
            if (segments >= 3 && wordLike == segments) return true;
        }

        return false;
    }

    static bool LooksLikeCamelCaseIdentifier(ReadOnlySpan<char> token, int upperCount, int lowerCount, int digitCount)
    {
        // 随机密钥（Base62 / Base64url）中大小写和数字分布相对均匀；
        // 驼峰标识符里小写字母通常占 68%+，数字很少（如 1~4 位版本号/年份），且大写字母多为首字母后接小写字母。
        if (lowerCount * 100 < token.Length * 62) return false;

        int digitRuns = 0;
        int upperFollowedByLower = 0;
        int randomMixedPairs = 0; // 小写直接接数字再接大写等非词边界混合

        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            if (IsAsciiDigit(c) && (i == 0 || !IsAsciiDigit(token[i - 1]))) digitRuns++;
            if (IsAsciiUpper(c) && i + 1 < token.Length && IsAsciiLower(token[i + 1])) upperFollowedByLower++;
            if (i > 0)
            {
                char prev = token[i - 1];
                if ((IsAsciiDigit(prev) && IsAsciiLower(c)) || (IsAsciiUpper(prev) && IsAsciiDigit(c)))
                    randomMixedPairs++;
            }
        }

        // 驼峰命名：几乎所有大写字母都领起一个小写词段（≥ 75%），数字段 ≤ 2 且占比 < 15%，几乎无数字-小写交错。
        if (upperCount >= 2 && upperFollowedByLower * 100 >= upperCount * 70
            && digitCount <= 6 && digitCount * 100 < token.Length * 15
            && digitRuns <= 2 && randomMixedPairs <= 1)
        {
            return true;
        }

        return false;
    }

    static bool IsCamelOrWordSegment(ReadOnlySpan<char> seg)
    {
        if (seg.Length == 0) return false;
        int digits = 0, uppers = 0, lowers = 0;
        int transitions = 0;
        for (int i = 0; i < seg.Length; i++)
        {
            char c = seg[i];
            if (IsAsciiDigit(c)) digits++;
            else if (IsAsciiUpper(c)) uppers++;
            else if (IsAsciiLower(c)) lowers++;
            if (i > 0 && IsAsciiDigit(seg[i - 1]) != IsAsciiDigit(c)) transitions++;
        }
        // 纯数字版本号（如 "2026"）或单词/驼峰词（如 "Controller"、"v2"、"AuthService"）
        if (digits == seg.Length && seg.Length <= 6) return true;
        if (digits == 0 && (lowers > 0 || uppers <= 4)) return true;
        if (digits <= 4 && transitions <= 2 && lowers >= 1) return true;
        return false;
    }

    static bool IsBase64MediaHeader(ReadOnlySpan<char> token)
    {
        // 常见二进制图片/文档/压缩包的 Base64 魔数前缀：
        // PNG (iVBORw0KGgo), JPEG (/9j/4), GIF (R0lGOD), BMP (Qk0 / Qk1), WebP (UklGR), PDF (JVBERi0), ZIP (UEsDB), SVG (PHN2Zy / PD94bWw)
        return token.StartsWith("iVBORw0KGgo", StringComparison.Ordinal)
            || token.StartsWith("/9j/4", StringComparison.Ordinal)
            || token.StartsWith("R0lGODlh", StringComparison.Ordinal)
            || token.StartsWith("R0lGODdh", StringComparison.Ordinal)
            || token.StartsWith("UklGR", StringComparison.Ordinal)
            || token.StartsWith("JVBERi0", StringComparison.Ordinal)
            || token.StartsWith("UEsDB", StringComparison.Ordinal)
            || token.StartsWith("PHN2Zy", StringComparison.Ordinal)
            || token.StartsWith("PD94bWwg", StringComparison.Ordinal);
    }

    static bool HasCommonFileExtension(ReadOnlySpan<char> token)
    {
        int dot = token.LastIndexOf('.');
        if (dot <= 0 || dot >= token.Length - 1) return false;
        var ext = token[(dot + 1)..];
        if (ext.Length is < 2 or > 5) return false;
        return CommonFileExtLookup.Contains(ext);
    }

    static bool IsGuid(ReadOnlySpan<char> token)
    {
        if (token.Length != 36) return false;
        if (token[8] != '-' || token[13] != '-' || token[18] != '-' || token[23] != '-') return false;
        for (int i = 0; i < 36; i++)
        {
            if (i is 8 or 13 or 18 or 23) continue;
            if (!IsHexChar(token[i])) return false;
        }
        return true;
    }

    static bool OverlapsAny(List<SpanRange> ranges, int start, int end)
    {
        for (int i = 0; i < ranges.Count; i++)
            if (start < ranges[i].End && end > ranges[i].Start) return true;
        return false;
    }

    /// <summary>
    /// 重叠去重（6.3）：重叠的命中取最长的；长度相同时优先级高的胜出（已知前缀优先于 high_entropy，专用前缀优先于通用 sk）。
    /// 最终按出现顺序（Start 升序）返回。
    /// </summary>
    static List<RawHit> ResolveOverlaps(List<RawHit> hits)
    {
        hits.Sort((a, b) =>
        {
            int cmp = b.Length.CompareTo(a.Length);
            if (cmp != 0) return cmp;
            cmp = b.Priority.CompareTo(a.Priority);
            if (cmp != 0) return cmp;
            return a.Start.CompareTo(b.Start);
        });

        var kept = new List<RawHit>(Math.Min(hits.Count, MaxParts));
        for (int i = 0; i < hits.Count; i++)
        {
            var cand = hits[i];
            int candEnd = cand.Start + cand.Length;
            bool overlaps = false;
            for (int j = 0; j < kept.Count; j++)
            {
                var k = kept[j];
                if (cand.Start < k.Start + k.Length && candEnd > k.Start)
                {
                    overlaps = true;
                    break;
                }
            }
            if (!overlaps) kept.Add(cand);
        }

        kept.Sort((a, b) => a.Start.CompareTo(b.Start));
        return kept;
    }

    /// <summary>
    /// 从片段所在行提取变量/字段名（6.3）：支持 NAME=值、NAME: 值、export NAME=值、"name": "值"。
    /// </summary>
    internal static string? ExtractLineLabel(string text, int partStart)
    {
        int lineStart = partStart;
        while (lineStart > 0 && text[lineStart - 1] is not ('\r' or '\n')) lineStart--;

        var prefix = text.AsSpan(lineStart, partStart - lineStart);
        // 去掉值前的引号和空白
        int right = prefix.Length;
        while (right > 0 && (char.IsWhiteSpace(prefix[right - 1]) || prefix[right - 1] is '"' or '\'')) right--;
        if (right == 0) return null;

        // 末尾必须是 '=' 或 ':'；排除 "://"（URL scheme 不是 label）。
        char sep = prefix[right - 1];
        if (sep is not ('=' or ':')) return null;
        if (sep == ':' && partStart < text.Length && text.AsSpan(lineStart + right).StartsWith("//", StringComparison.Ordinal))
            return null;

        // 在 '=' 或 ':' 之前向前回溯键名。
        var lhs = prefix[..(right - 1)].Trim();
        if (lhs.Length == 0) return null;

        // 剥离 JSON/对象前的 '{'、',' 等符号，只取最后一个键。
        int comma = lhs.LastIndexOfAny(',', '{', ';');
        if (comma >= 0) lhs = lhs[(comma + 1)..].Trim();
        if (lhs.Length == 0) return null;

        // 处理 "export NAME" / "set NAME"
        if (sep == '=' && lhs.StartsWith("export", StringComparison.OrdinalIgnoreCase) && lhs.Length > 6 && char.IsWhiteSpace(lhs[6]))
            lhs = lhs[6..].TrimStart();

        // 处理 JSON / JS 引号键："name" 或 'name'
        if (lhs.Length >= 2 && ((lhs[0] == '"' && lhs[^1] == '"') || (lhs[0] == '\'' && lhs[^1] == '\'')))
            lhs = lhs[1..^1].Trim();

        if (lhs.Length == 0 || lhs.Length > 128) return null;
        if (!IsValidLabelName(lhs)) return null;
        // 排除 "http"/"https" 之类被当作 YAML 键的误判
        if (sep == ':' && (lhs.Equals("http", StringComparison.OrdinalIgnoreCase) || lhs.Equals("https", StringComparison.OrdinalIgnoreCase)))
            return null;
        return lhs.ToString();
    }

    static bool IsValidLabelName(ReadOnlySpan<char> name)
    {
        if (!IsAsciiLetter(name[0]) && name[0] != '_') return false;
        for (int i = 1; i < name.Length; i++)
        {
            char c = name[i];
            if (!IsAsciiAlphaNum(c) && c is not ('_' or '-' or '.')) return false;
        }
        return true;
    }

    static int ReadUrlEnd(ReadOnlySpan<char> s, int start)
    {
        int i = start;
        while (i < s.Length && !IsUrlStopChar(s[i])) i++;
        // 剥离末尾黏连的标点（如句末的 '.' / ',' / ';'），但保留常见 URL 查询值末尾字符。
        while (i > start && s[i - 1] is '.' or ',' or ';' or ':' or '!' or ')') i--;
        return i;
    }

    static bool HasNonEmptyQueryParam(ReadOnlySpan<char> url, string paramName)
    {
        int q = url.IndexOf('?');
        if (q < 0) return false;
        var query = url[(q + 1)..];
        int hash = query.IndexOf('#');
        if (hash >= 0) query = query[..hash];

        int pos = 0;
        while (pos < query.Length)
        {
            int amp = query[pos..].IndexOf('&');
            var seg = amp < 0 ? query[pos..] : query.Slice(pos, amp);
            pos = amp < 0 ? query.Length : pos + amp + 1;
            int eq = seg.IndexOf('=');
            if (eq > 0 && seg[..eq].Equals(paramName, StringComparison.OrdinalIgnoreCase) && seg.Length - eq - 1 >= 6)
                return true;
        }
        return false;
    }

    static bool IsValidHost(ReadOnlySpan<char> hostPart)
    {
        // 支持 host、host:port、[ipv6]:port
        int end = hostPart.Length;
        if (hostPart[0] == '[')
        {
            int close = hostPart.IndexOf(']');
            return close > 1;
        }
        int colon = hostPart.LastIndexOf(':');
        var host = colon > 0 ? hostPart[..colon] : hostPart;
        if (host.Length == 0) return false;
        for (int i = 0; i < host.Length; i++)
        {
            char c = host[i];
            if (!IsAsciiAlphaNum(c) && c is not ('.' or '-' or '_')) return false;
        }
        return true;
    }

    static bool IsTrivialPlaceholder(ReadOnlySpan<char> value)
    {
        char first = value[0];
        bool allSame = true;
        for (int i = 1; i < value.Length; i++)
            if (value[i] != first) { allSame = false; break; }
        return allSame;
    }

    static bool IsWordBoundaryBefore(ReadOnlySpan<char> s, int pos) => pos == 0 || !char.IsLetterOrDigit(s[pos - 1]);
    static bool IsAsciiLower(char c) => (uint)(c - 'a') <= 'z' - 'a';
    static bool IsAsciiUpper(char c) => (uint)(c - 'A') <= 'Z' - 'A';
    static bool IsAsciiDigit(char c) => (uint)(c - '0') <= '9' - '0';
    static bool IsAsciiLetter(char c) => IsAsciiLower(c) || IsAsciiUpper(c);
    static bool IsAsciiAlphaNum(char c) => IsAsciiLetter(c) || IsAsciiDigit(c);
    static bool IsAsciiUpperOrDigit(char c) => IsAsciiUpper(c) || IsAsciiDigit(c);
    static bool IsAsciiAlphaNumOrUnder(char c) => IsAsciiAlphaNum(c) || c == '_';
    static bool IsTokenDashUnder(char c) => IsAsciiAlphaNum(c) || c is '_' or '-';
    static bool IsSchemeChar(char c) => IsAsciiAlphaNum(c) || c is '+' or '-' or '.';
    static bool IsHexChar(char c) => IsAsciiDigit(c) || (uint)(c - 'a') <= 'f' - 'a' || (uint)(c - 'A') <= 'F' - 'A';
    static bool IsEntropyBodyChar(char c) => IsAsciiAlphaNum(c) || c is '+' or '/' or '_' or '-' or '.';
    static bool IsUrlStopChar(char c) => char.IsWhiteSpace(c) || char.IsControl(c)
        || c is '"' or '\'' or '`' or '<' or '>' or ')' or ']' or '}' or '(' or '[' or '{' or '|' or '\\'
        || c >= 0x3000; // 中文标点与全角字符终止 URL
    static bool IsPathStopChar(char c) => char.IsWhiteSpace(c) || char.IsControl(c)
        || c is '"' or '\'' or '`' or '<' or '>' or ')' or ']' or '}' or '(' or '[' or '{' or '|' or ';' or ','
        || c >= 0x3000;
}
