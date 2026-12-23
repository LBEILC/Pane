// JSON 工具的文字处理（设计负责人，2026-12-23，issue 135）：校验、格式化、压缩、转义、Unicode 互转。不碰界面、不联网、不落盘。
// 规则和用例同原型 prototype/json-core.js，docs/design.md「JSON 工具」。
// 逐个记号照原文搬，不经过解析成对象再写回：键的顺序、重复的键、1.0 和超长数字的写法都不变。
using System.Buffers;
using System.Globalization;
using System.Text;

namespace Pane.Services.Json;

public enum JsonMode { Format, Compact, Escape, Unescape, ToUnicode, FromUnicode }

public enum JsonErrorCode
{
    Empty, UnclosedString, ControlChar, BadEscape, Incomplete, MissingValue, MissingComma, MissingColon, TrailingComma, ExtraComma,
    Extra, Comment, FullWidth, Unexpected, Mismatch, SingleQuote, KeyQuote, BadNumber, BadWord,
}

/// <summary>哪里不合语法。<see cref="Argument"/> 是提示里要写出来的那个字符或词；行列从 1 数，一个 emoji 算一列。</summary>
public sealed record JsonError(JsonErrorCode Code, string Argument, int Position, int Length, int Line, int Column);

internal enum JsonTokenKind : byte { Open, Close, Comma, Colon, String, Word }
internal readonly record struct JsonToken(JsonTokenKind Kind, int Start, int Length);

/// <summary>处理一次的结果。<see cref="Text"/> 为 null 时没有结果：看 <see cref="Error"/>（格式有误）或 <see cref="Nested"/>（整段是转义过的 JSON，给出去转义后的文字）。</summary>
public sealed record JsonOutcome(string? Text, JsonError? Error = null, string? Nested = null, int Count = 0, int Kept = 0);

public static class JsonText
{
    // 嵌套再深，缩进也只到这一层：几千层的括号按层缩进会撑出几百兆空格
    const int MaxIndentDepth = 100;
    const int MaxMark = 40;

    public static JsonOutcome Run(string text, JsonMode mode, string indent = "  ", bool restore = false, CancellationToken token = default)
    {
        if (mode is JsonMode.Format or JsonMode.Compact)
        {
            var (tokens, error) = Scan(text, token);
            // 整段是一个字符串时格式化没有意义：多半是转义过的 JSON
            if ((error != null || tokens.Count == 1) && Nested(text, token) is { } nested) return new(null, Nested: nested);
            if (error != null) return new(null, error);
            return new(mode == JsonMode.Format ? Format(text, tokens, indent, restore, token) : Compact(text, tokens, restore, token));
        }
        int kept = 0;
        var (result, count) = mode switch
        {
            JsonMode.Escape => Escape(text),
            JsonMode.Unescape => Unescape(text, out kept),
            JsonMode.ToUnicode => ToUnicode(text),
            _ => FromUnicode(text),
        };
        return new(result, Count: count, Kept: kept);
    }

    public static JsonError? Check(string text) => Scan(text, default).Error;

    // ---------------- 校验 ----------------

    enum Want { Value, First, Key, Colon, Comma, End }

    sealed class Fail(JsonErrorCode code, int position, string argument = "", int length = 1) : Exception
    {
        public JsonErrorCode Code => code;
        public int Position => position;
        public string Argument => argument;
        public int Length => length;
    }

    internal static (List<JsonToken> Tokens, JsonError? Error) Scan(string text, CancellationToken token)
    {
        var tokens = new List<JsonToken>();
        try { Scan(text, tokens, token); return (tokens, null); }
        catch (Fail e)
        {
            var (line, column) = Locate(text, e.Position);
            return (tokens, new(e.Code, e.Argument, e.Position, e.Length, line, column));
        }
    }

    // 用自己的栈，不递归，嵌套再深也不会溢出
    static void Scan(string text, List<JsonToken> tokens, CancellationToken token)
    {
        var stack = new Stack<char>();   // 等着收的括号
        int i = text.StartsWith('\ufeff') ? 1 : 0, comma = -1;
        var want = Want.Value;
        void After() => want = stack.Count > 0 ? Want.Comma : Want.End;
        char Last() => tokens.Count > 0 ? text[tokens[^1].Start] : '\0';

        for (int step = 0; ; step++)
        {
            if ((step & 0xFFF) == 0) token.ThrowIfCancellationRequested();
            while (i < text.Length && IsSpace(text[i])) i++;
            if (i >= text.Length)
            {
                if (want == Want.End) return;
                if (tokens.Count == 0) throw new Fail(JsonErrorCode.Empty, 0);
                throw new Fail(stack.Count > 0 ? JsonErrorCode.Incomplete : JsonErrorCode.MissingValue, text.AsSpan().TrimEnd().Length - 1, stack.Count > 0 ? stack.Peek().ToString() : "");
            }
            char c = text[i];
            if (want == Want.End) throw new Fail(JsonErrorCode.Extra, i, "", Mark(text, i));
            if (c == '/' && i + 1 < text.Length && text[i + 1] is '/' or '*') throw new Fail(JsonErrorCode.Comment, i, "", 2);
            if ("，：“”｛｝【】［］、".Contains(c)) throw new Fail(JsonErrorCode.FullWidth, i, c.ToString());

            if (c is '}' or ']')
            {
                if (stack.Count == 0) throw new Fail(JsonErrorCode.Unexpected, i, c.ToString());
                if (stack.Peek() != c) throw new Fail(JsonErrorCode.Mismatch, i, stack.Peek().ToString());
                if (want == Want.Colon) throw new Fail(JsonErrorCode.MissingColon, i);
                if (want is Want.Value or Want.Key && comma >= 0 && Last() == ',') throw new Fail(JsonErrorCode.TrailingComma, comma);
                if (want == Want.Value && c == '}') throw new Fail(JsonErrorCode.MissingValue, i);
                tokens.Add(new(JsonTokenKind.Close, i, 1)); stack.Pop(); i++; After();
                continue;
            }
            if (want == Want.Comma)
            {
                if (c != ',') throw new Fail(JsonErrorCode.MissingComma, i, "", Mark(text, i));
                tokens.Add(new(JsonTokenKind.Comma, i, 1)); comma = i; i++;
                want = stack.Peek() == '}' ? Want.Key : Want.Value;
                continue;
            }
            if (want == Want.Colon)
            {
                if (c != ':') throw new Fail(JsonErrorCode.MissingColon, i, "", Mark(text, i));
                tokens.Add(new(JsonTokenKind.Colon, i, 1)); i++; want = Want.Value;
                continue;
            }
            if (c == ',') throw new Fail(Last() == ',' ? JsonErrorCode.ExtraComma : JsonErrorCode.MissingValue, i);
            if (c == '\'') throw new Fail(JsonErrorCode.SingleQuote, i);
            bool key = want == Want.Key || want == Want.First && stack.Peek() == '}';
            if (key && c != '"') throw new Fail(JsonErrorCode.KeyQuote, i, "", Math.Clamp(WordLength(text, i), 1, MaxMark));
            if (c == '"')
            {
                int end = StringEnd(text, i);
                tokens.Add(new(JsonTokenKind.String, i, end - i)); i = end;
                if (key) want = Want.Colon; else After();
                continue;
            }
            if (c is '{' or '[') { tokens.Add(new(JsonTokenKind.Open, i, 1)); stack.Push(c == '{' ? '}' : ']'); i++; want = Want.First; continue; }
            int length = Math.Max(1, WordLength(text, i));
            var word = text.AsSpan(i, length);
            if (c is '-' or '+' or '.' || char.IsAsciiDigit(c)) { if (!IsNumber(word)) throw BadWord(JsonErrorCode.BadNumber); }
            else if (word is not ("true" or "false" or "null")) throw BadWord(JsonErrorCode.BadWord);
            tokens.Add(new(JsonTokenKind.Word, i, length)); i += length; After();

            Fail BadWord(JsonErrorCode code) => new(code, i, Cut(text, i, Math.Min(length, 24)), Math.Min(length, MaxMark));
        }
    }

    static bool IsSpace(char c) => c is ' ' or '\t' or '\r' or '\n';

    // 截短时不把一个 emoji 劈成两半
    static string Cut(string text, int start, int length) =>
        length > 1 && char.IsHighSurrogate(text[start + length - 1]) ? text.Substring(start, length - 1) : text.Substring(start, length);

    static readonly SearchValues<char> WordEnds = SearchValues.Create(":,{}[]\"");
    static int WordLength(string text, int start)
    {
        int i = start;
        while (i < text.Length && !char.IsWhiteSpace(text[i]) && !WordEnds.Contains(text[i])) i++;
        return i - start;
    }

    // 出错处标出整个词（「"delay"」而不是一个引号），太长只标前一段
    static int Mark(string text, int start)
    {
        if (text[start] != '"') return Math.Clamp(WordLength(text, start), 1, MaxMark);
        int i = start + 1, end = Math.Min(text.Length, start + MaxMark);
        while (i < end && text[i] is not ('\r' or '\n'))
        {
            if (text[i] == '"') { i++; break; }
            i += text[i] == '\\' ? 2 : 1;
        }
        return Math.Min(i, end) - start;
    }

    static int StringEnd(string text, int from)
    {
        for (int i = from + 1; ;)
        {
            if (i >= text.Length) throw new Fail(JsonErrorCode.UnclosedString, from);
            char c = text[i];
            if (c == '"') return i + 1;
            if (c is '\n' or '\r') throw new Fail(JsonErrorCode.UnclosedString, from);
            if (c < ' ') throw new Fail(JsonErrorCode.ControlChar, i);
            if (c != '\\') { i++; continue; }
            char next = i + 1 < text.Length ? text[i + 1] : '\n';
            if (next is '\n' or '\r') throw new Fail(JsonErrorCode.UnclosedString, from);
            if (next == 'u') { if (Hex(text, i + 2) < 0) throw new Fail(JsonErrorCode.BadEscape, i, "\\u", 2); i += 6; }
            else if ("\"\\/bfnrt".Contains(next)) i += 2;
            else throw new Fail(JsonErrorCode.BadEscape, i, Cut(text, i, Math.Min(char.IsHighSurrogate(next) ? 3 : 2, text.Length - i)), 2);
        }
    }

    // 4 位十六进制；不是给 -1
    static int Hex(string text, int start)
    {
        if (start + 4 > text.Length) return -1;
        int value = 0;
        for (int k = start; k < start + 4; k++)
        {
            if (!char.IsAsciiHexDigit(text[k])) return -1;
            value = value * 16 + Convert.ToInt32(text[k].ToString(), 16);
        }
        return value;
    }

    static bool IsNumber(ReadOnlySpan<char> s)
    {
        int i = 0;
        static int Digits(ReadOnlySpan<char> s, int i) { int from = i; while (i < s.Length && char.IsAsciiDigit(s[i])) i++; return i - from; }
        if (i < s.Length && s[i] == '-') i++;
        int whole = Digits(s, i);
        if (whole == 0 || whole > 1 && s[i] == '0') return false;
        i += whole;
        if (i < s.Length && s[i] == '.') { int n = Digits(s, ++i); if (n == 0) return false; i += n; }
        if (i < s.Length && s[i] is 'e' or 'E')
        {
            i++;
            if (i < s.Length && s[i] is '+' or '-') i++;
            int n = Digits(s, i); if (n == 0) return false; i += n;
        }
        return i == s.Length;
    }

    static (int Line, int Column) Locate(string text, int position)
    {
        int line = 1, start = 0;
        for (int i = 0; i < position; i++)
        {
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n' && i + 1 < position) i++;
            else if (text[i] is not ('\r' or '\n')) continue;
            line++; start = i + 1;
        }
        int column = 1;
        for (int i = start; i < position; i++) if (!(char.IsLowSurrogate(text[i]) && i > start && char.IsHighSurrogate(text[i - 1]))) column++;
        return (line, column);
    }

    // ---------------- 格式化、压缩 ----------------

    static void Append(StringBuilder to, string text, JsonToken t, bool restore)
    {
        if (restore && t.Kind == JsonTokenKind.String && text.AsSpan(t.Start, t.Length).Contains("\\u", StringComparison.Ordinal)) to.Append(FromUnicode(text.Substring(t.Start, t.Length)).Text);
        else to.Append(text, t.Start, t.Length);
    }

    static string Format(string text, List<JsonToken> tokens, string indent, bool restore, CancellationToken token)
    {
        var to = new StringBuilder(text.Length * 2);
        int depth = 0;
        for (int i = 0; i < tokens.Count; i++)
        {
            if ((i & 0xFFF) == 0) token.ThrowIfCancellationRequested();
            var t = tokens[i];
            JsonTokenKind? prev = i > 0 ? tokens[i - 1].Kind : null;
            if (t.Kind == JsonTokenKind.Close) { depth--; if (prev != JsonTokenKind.Open) Line(); }
            else if (prev is JsonTokenKind.Open or JsonTokenKind.Comma) Line();
            if (t.Kind == JsonTokenKind.Colon) to.Append(": "); else Append(to, text, t, restore);
            if (t.Kind == JsonTokenKind.Open) depth++;
        }
        return to.ToString();
        void Line() { to.Append('\n'); for (int k = Math.Min(depth, MaxIndentDepth); k > 0; k--) to.Append(indent); }
    }

    static string Compact(string text, List<JsonToken> tokens, bool restore, CancellationToken token)
    {
        var to = new StringBuilder(text.Length);
        for (int i = 0; i < tokens.Count; i++)
        {
            if ((i & 0xFFF) == 0) token.ThrowIfCancellationRequested();
            Append(to, text, tokens[i], restore);
        }
        return to.ToString();
    }

    // ---------------- Unicode ----------------

    /// <summary>
    /// <c>\uXXXX</c> → 文字。成对反斜杠跳过（<c>\\u4e2d</c> 是反斜杠加 u4e2d）；控制字符、引号、反斜杠和落单的代理项保留原样，还原后仍是同一份 JSON。
    /// </summary>
    public static (string Text, int Count) FromUnicode(string text)
    {
        var to = new StringBuilder(text.Length);
        int count = 0, i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c != '\\' || i + 1 >= text.Length) { to.Append(c); i++; continue; }
            if (text[i + 1] == '\\') { to.Append("\\\\"); i += 2; continue; }
            int code = text[i + 1] == 'u' ? Hex(text, i + 2) : -1;
            if (code < 0) { to.Append(c); i++; continue; }
            if (code is >= 0xD800 and <= 0xDBFF && i + 7 < text.Length && text[i + 6] == '\\' && text[i + 7] == 'u' && Hex(text, i + 8) is >= 0xDC00 and <= 0xDFFF and var low)
            { to.Append((char)code).Append((char)low); count++; i += 12; continue; }
            if (code is < 0x20 or (>= 0x7F and < 0xA0) or 0x22 or 0x5C or (>= 0xD800 and <= 0xDFFF) or 0x2028 or 0x2029 or 0xFEFF) to.Append(text, i, 6);
            else { to.Append((char)code); count++; }
            i += 6;
        }
        return (to.ToString(), count);
    }

    public static (string Text, int Count) ToUnicode(string text)
    {
        var to = new StringBuilder(text.Length);
        int count = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c < 0x80) { to.Append(c); continue; }
            AppendCode(to, c);
            if (!(char.IsLowSurrogate(c) && i > 0 && char.IsHighSurrogate(text[i - 1]))) count++;
        }
        return (to.ToString(), count);
    }
    static void AppendCode(StringBuilder to, char c) => to.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));

    // ---------------- 转义 ----------------

    /// <summary>写成能放进双引号里的样子；不加外层引号，多半是贴进已经写好引号的代码里。</summary>
    public static (string Text, int Count) Escape(string text)
    {
        var to = new StringBuilder(text.Length + 16);
        int count = 0;
        foreach (char c in text)
        {
            if (c >= ' ' && c is not ('"' or '\\')) { to.Append(c); continue; }
            count++;
            switch (c)
            {
                case '"': to.Append("\\\""); break;
                case '\\': to.Append("\\\\"); break;
                case '\n': to.Append("\\n"); break;
                case '\r': to.Append("\\r"); break;
                case '\t': to.Append("\\t"); break;
                case '\b': to.Append("\\b"); break;
                case '\f': to.Append("\\f"); break;
                default: AppendCode(to, c); break;
            }
        }
        return (to.ToString(), count);
    }

    /// <summary>带不带外层引号都行；认不出的转义原样保留，个数在 <paramref name="kept"/>。</summary>
    public static (string Text, int Count) Unescape(string text, out int kept)
    {
        var trimmed = text.Trim();
        bool quoted = Quoted(trimmed);
        var source = quoted ? trimmed[1..^1] : text;
        var to = new StringBuilder(source.Length);
        int count = quoted ? 1 : 0;
        kept = 0;
        for (int i = 0; i < source.Length; i++)
        {
            char c = source[i];
            if (c != '\\' || i + 1 >= source.Length) { to.Append(c); continue; }
            char next = source[++i];
            if (next == 'u' && Hex(source, i + 1) is >= 0 and var code) { to.Append((char)code); i += 4; count++; continue; }
            char? plain = next switch { '"' or '\\' or '/' or '\'' => next, 'n' => '\n', 'r' => '\r', 't' => '\t', 'b' => '\b', 'f' => '\f', _ => null };
            if (plain is { } p) { to.Append(p); count++; } else { to.Append(c).Append(next); kept++; }
        }
        return (to.ToString(), count);
    }

    // 整段就是一个带引号的字符串：第一个没转义的引号正好在最后
    static bool Quoted(string t)
    {
        if (t.Length < 2 || t[0] != '"') return false;
        for (int i = 1; i < t.Length; i++)
        {
            if (t[i] == '\\') i++;
            else if (t[i] == '"') return i == t.Length - 1;
        }
        return false;
    }

    /// <summary>整段是转义过的 JSON（日志里常见的 <c>"{\"a\":1}"</c> 或 <c>{\"a\":1}</c>）时给出还原后的文字，不是就给 null。只认对象和数组。</summary>
    public static string? Nested(string text, CancellationToken token = default)
    {
        if (!text.Contains("\\\"", StringComparison.Ordinal)) return null;
        var plain = Unescape(text, out _).Text;
        return plain.AsSpan().TrimStart() is ['{' or '[', ..] && Scan(plain, token).Error == null ? plain : null;
    }

    // ---------------- 像不像 JSON ----------------

    /// <summary>剪贴板、启动器附件判断「像 JSON」用：只看头尾和 <c>\uXXXX</c>，不解析，长文字也很快。</summary>
    public static bool Looks(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return LooksJson(text.AsSpan().Trim()) || HasUnicode(text);
    }

    static readonly SearchValues<char> Inside = SearchValues.Create("\"\\0123456789[]{}");
    static bool LooksJson(ReadOnlySpan<char> t)
    {
        // 整段带引号（转义过的）时看引号里面；头尾的引号可以只有一个
        var body = t;
        if (body[0] == '"') body = body[1..].TrimStart();
        if (body.Length > 0 && body[^1] == '"') body = body[..^1].TrimEnd();
        if (body.Length < 2 || body[0] is not ('{' or '[') || body[^1] is not ('}' or ']')) return false;
        if (!t[1..].ContainsAny(Inside)) return false;
        if (!t.ContainsAny(':', ',') && body[1..^1].Trim().Length > 0) return false;
        // [提醒] 这类方括号开头的普通文字
        return t[0] != '[' || t[1] is '"' or '{' or '[' or ']' or 't' or 'f' or 'n' or '-' || char.IsAsciiDigit(t[1]) || char.IsWhiteSpace(t[1]) && LooksArray(t);
    }
    // 方括号后先换行或空格：看第一个有内容的字符
    static bool LooksArray(ReadOnlySpan<char> t) => t[1..].TrimStart() is [var first, ..] && (first is '"' or '{' or '[' or ']' or 't' or 'f' or 'n' or '-' || char.IsAsciiDigit(first));

    static bool HasUnicode(string text)
    {
        for (int i = text.IndexOf("\\u", StringComparison.Ordinal); i >= 0; i = text.IndexOf("\\u", i + 2, StringComparison.Ordinal))
            if (Hex(text, i + 2) >= 0) return true;
        return false;
    }

    /// <summary>不像 JSON、但带 <c>\uXXXX</c> 的普通文字（日志里的一句中文）：打开窗口时直接用「Unicode 转中文」。</summary>
    public static bool PlainUnicode(string text) => text.AsSpan().TrimStart() is not (['"' or '{' or '[', ..]) && HasUnicode(text);
}
