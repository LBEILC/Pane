namespace Pane.Services.Clipboard;

/// <summary>
/// 敏感条目的 hint 掩码生成（任务 200 6.5 节）。
/// 省略号使用单个 U+2026（…），不可展露时使用四个 U+2022（••••）。
/// </summary>
internal static class SensitiveHint
{
    internal const string Masked = "••••";
    internal const char Ellipsis = '…';

    /// <summary>对已识别出的单个片段生成 hint。</summary>
    public static string ForPart(string kind, ReadOnlySpan<char> value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0) return Masked;

        if (kind == "webhook")
            return UrlHint(trimmed);

        if (kind == "connection_string")
            return trimmed.Contains("://", StringComparison.Ordinal) ? UrlHint(trimmed) : SemicolonConnectionHint(trimmed);

        if (kind == "private_key")
            return PrivateKeyHint(trimmed);

        return MaskScalar(trimmed);
    }

    /// <summary>无片段时（来源标记或手动标记）对整段正文生成 hint。</summary>
    public static string ForWholeText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return Masked;
        var trimmed = text.AsSpan().Trim();
        if (trimmed.Length == 0 || trimmed.Length > 256) return Masked;
        for (int i = 0; i < trimmed.Length; i++)
            if (char.IsWhiteSpace(trimmed[i])) return Masked;
        return MaskScalar(trimmed);
    }

    static string MaskScalar(ReadOnlySpan<char> value)
    {
        if (value.Length <= 8 || value.Length > 256) return Masked;
        if (value.Length >= 20)
            return string.Concat(SafePrefix(value, 4), "…", SafeSuffix(value, 4));
        return string.Concat(SafePrefix(value, 2), "…", SafeSuffix(value, 2));
    }

    static string UrlHint(ReadOnlySpan<char> url)
    {
        int schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0) return MaskScalar(url);

        var scheme = url[..schemeEnd];
        int authStart = schemeEnd + 3;
        int restStart = authStart;
        while (restStart < url.Length && url[restStart] is not ('/' or '?' or '#')) restStart++;

        var authority = url[authStart..restStart];
        // 去掉 user:pass@，绝不在 hint 中保留凭据。
        int at = authority.LastIndexOf('@');
        var hostPart = at >= 0 ? authority[(at + 1)..] : authority;
        if (hostPart.Length == 0) return Masked;

        // 末尾 4 位仅当来自路径/查询（不含用户名密码）时拼上；否则不拼。
        string tail = "";
        int afterAuthority = restStart;
        if (url.Length - afterAuthority >= 4)
        {
            tail = SafeSuffix(url, 4);
        }
        else if (at < 0 && url.Length >= 4)
        {
            tail = SafeSuffix(url, 4);
        }
        return $"{scheme.ToString().ToLowerInvariant()}://{hostPart.ToString()}/{Ellipsis}{tail}";
    }

    static string SemicolonConnectionHint(ReadOnlySpan<char> text)
    {
        int pos = 0;
        while (pos < text.Length)
        {
            int semi = text[pos..].IndexOf(';');
            var segment = semi < 0 ? text[pos..] : text.Slice(pos, semi);
            pos = semi < 0 ? text.Length : pos + semi + 1;

            int eq = segment.IndexOf('=');
            if (eq <= 0) continue;
            var key = segment[..eq].Trim();
            var val = segment[(eq + 1)..].Trim().Trim("\"'".AsSpan());
            if (val.Length == 0) continue;
            if (key.Equals("Server", StringComparison.OrdinalIgnoreCase)
                || key.Equals("Host", StringComparison.OrdinalIgnoreCase)
                || key.Equals("Data Source", StringComparison.OrdinalIgnoreCase))
            {
                return $"{val.ToString()}{Ellipsis}";
            }
        }
        return Masked;
    }

    static string PrivateKeyHint(ReadOnlySpan<char> block)
    {
        const string beginPrefix = "-----BEGIN ";
        const string beginSuffix = "PRIVATE KEY-----";
        int beginIdx = block.IndexOf(beginPrefix, StringComparison.Ordinal);
        if (beginIdx < 0) return Masked;
        int keyEnd = block[(beginIdx + beginPrefix.Length)..].IndexOf(beginSuffix, StringComparison.Ordinal);
        if (keyEnd < 0) return Masked;

        var typeSpan = block.Slice(beginIdx + beginPrefix.Length, keyEnd);
        int bodyStart = beginIdx + beginPrefix.Length + keyEnd + beginSuffix.Length;
        int endIdx = block[bodyStart..].IndexOf("-----END ", StringComparison.Ordinal);
        var body = endIdx >= 0 ? block.Slice(bodyStart, endIdx) : block[bodyStart..];

        Span<char> tail = stackalloc char[4];
        int count = 0;
        for (int i = body.Length - 1; i >= 0 && count < 4; i--)
        {
            char c = body[i];
            if (!char.IsWhiteSpace(c)) tail[3 - count++] = c;
        }
        string suffix = count == 4 ? new string(tail) : "";
        return $"BEGIN {typeSpan.ToString()}PRIVATE KEY{Ellipsis}{suffix}";
    }

    static string SafePrefix(ReadOnlySpan<char> s, int count)
    {
        int len = Math.Min(count, s.Length);
        if (len > 0 && len < s.Length && char.IsHighSurrogate(s[len - 1])) len--;
        return s[..len].ToString();
    }

    static string SafeSuffix(ReadOnlySpan<char> s, int count)
    {
        int start = Math.Max(0, s.Length - count);
        if (start > 0 && char.IsLowSurrogate(s[start])) start++;
        return s[start..].ToString();
    }
}
