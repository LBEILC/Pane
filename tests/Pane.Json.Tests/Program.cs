// JSON 工具的文字处理用例，和原型 prototype/tools/check-json-core.cjs 同一批，另加和 System.Text.Json 的对照。
using System.Diagnostics;
using System.Text.Json;
using Pane.Services.Json;

int checks = 0;
void Eq<T>(T got, T want, string name) { checks++; if (!EqualityComparer<T>.Default.Equals(got, want)) throw new Exception($"{name}：得到 {got}，应为 {want}"); }
string Fmt(string s, string indent = "  ", bool restore = false) => JsonText.Run(s, JsonMode.Format, indent, restore).Text ?? throw new Exception("没有结果：" + s);
string Compact(string s, bool restore = false) => JsonText.Run(s, JsonMode.Compact, restore: restore).Text ?? throw new Exception("没有结果：" + s);
bool Standard(string s) { try { using var _ = JsonDocument.Parse(s, new JsonDocumentOptions { MaxDepth = 100000 }); return true; } catch (JsonException) { return false; } }

// 合法与否和标准解析器一致，压缩后内容不变
string[] good = ["{}", "[]", " [ ] ", "{\"a\":{}}", "[[],[1]]", "1", "\"x\"", "null", "-0", "1e5", "{\"a\":1,\"b\":[true,false,null],\"c\":{\"d\":\"\\u4e2d\\n\"}}", "\n{\"a\" : 1 }\r\n", "[\"\\/\"]", "[1.5E-3,0.0]"];
string[] bad = ["", " ", "{", "[1", "{\"a\"", "{\"a\":", "{\"a\":1,}", "[1,]", "[,1]", "[1,,2]", "{a:1}", "{'a':1}", "{\"a\" 1}", "{\"a\":1 \"b\":2}", "[1}", "01", "+1", ".5", "1.", "1e", "-", "True", "undefined", "\"a", "\"a\nb\"", "\"\\x\"", "\"\\u12\"", "\"\\", "{} {}", "]", "[1]//x", "{\"a\":}", "{,}", "{\"a\"}", "\"\t\"", "{\"a\"：1}", "[NaN]", ","];
foreach (var s in good)
{
    Eq(Standard(s) && JsonText.Check(s) == null, true, s);
    Eq(JsonElement.DeepEquals(JsonDocument.Parse(Compact(s)).RootElement, JsonDocument.Parse(s).RootElement), true, "压缩 " + s);
}
foreach (var s in bad) Eq(Standard(s) || JsonText.Check(s) == null, false, s);

// 随机改坏一个字符，合法与否仍和标准解析器一致，报错位置总在范围内
var random = new Random(120);
const string seed = "{\"id\":12,\"名\":[1.5,-2e3,\"\\u4e2d\\n\",{\"x\":null}],\"ok\":true,\"s\":\"a\\\\b\"}";
const string pool = "{}[],:\"\\0123.eE+-tnu \n'/";
for (int n = 0; n < 20000; n++)
{
    var chars = seed.ToList();
    for (int k = random.Next(1, 3); k > 0; k--)
    {
        int at = random.Next(chars.Count);
        switch (random.Next(3)) { case 0: chars.RemoveAt(at); break; case 1: chars[at] = pool[random.Next(pool.Length)]; break; default: chars.Insert(at, pool[random.Next(pool.Length)]); break; }
    }
    var s = new string(chars.ToArray());
    var error = JsonText.Check(s);
    Eq(error == null, Standard(s), "对照 " + s);
    if (error != null) Eq(error.Position >= 0 && error.Length > 0 && error.Position < s.Length, true, "位置 " + s);
    else Eq(Compact(Fmt(s)), Compact(s), "往返 " + s);
}

// 排版
Eq(Fmt("{\"a\":{},\"b\":[],\"c\":[1,{\"d\":[2]}]}"), "{\n  \"a\": {},\n  \"b\": [],\n  \"c\": [\n    1,\n    {\n      \"d\": [\n        2\n      ]\n    }\n  ]\n}", "两空格");
Eq(Fmt("[[],{}]", "\t"), "[\n\t[],\n\t{}\n]", "Tab");
Eq(Compact("{ \"b\" : 1.0,\n \"a\":12345678901234567890, \"b\":1E+2 }"), "{\"b\":1.0,\"a\":12345678901234567890,\"b\":1E+2}", "数字写法、键顺序、重复键不变");
var deep = new string('[', 20000) + new string(']', 20000);
Eq(JsonText.Check(deep), null, "嵌套很深不溢出");
Eq(Fmt(deep, "    ").Length < 20_000_000, true, "嵌套很深时缩进有上限");

// 报错的原因和位置
void At(string s, JsonErrorCode code, int line, int column, string argument, string name)
{
    var e = JsonText.Check(s) ?? throw new Exception(name + "：没有报错");
    Eq((e.Code, e.Line, e.Column, e.Argument), (code, line, column, argument), name);
}
At("{\n  \"a\": 1\n  \"b\": 2\n}", JsonErrorCode.MissingComma, 3, 3, "", "缺逗号");
At("{\"a\":1,}", JsonErrorCode.TrailingComma, 1, 7, "", "末尾逗号");
Eq(JsonText.Check("{\"a\":1 \"delay\":2}")!.Length, 7, "标出整个词");
At("[1,,2]", JsonErrorCode.ExtraComma, 1, 4, "", "多余逗号");
At("{\"a\":[1,2", JsonErrorCode.Incomplete, 1, 9, "]", "不完整");
At("{\"a\":1]", JsonErrorCode.Mismatch, 1, 7, "}", "括号不匹配");
At("{'a':1}", JsonErrorCode.SingleQuote, 1, 2, "", "单引号");
At("{a:1}", JsonErrorCode.KeyQuote, 1, 2, "", "属性名没加引号");
At("{\"a\":True}", JsonErrorCode.BadWord, 1, 6, "True", "True");
At("{\"a\":01}", JsonErrorCode.BadNumber, 1, 6, "01", "数字");
At("{\"a\"：\"b\"}", JsonErrorCode.FullWidth, 1, 5, "：", "中文标点");
At("{\"😀\":1 2}", JsonErrorCode.MissingComma, 1, 8, "", "emoji 算一列");
At("{\"a\":1}\r\nx", JsonErrorCode.Extra, 2, 1, "", "CRLF 只算一行");
At("{\"a\":1}\rx", JsonErrorCode.Extra, 2, 1, "", "CR 也算一行");
At("{\"a\":\"x\ny\"}", JsonErrorCode.UnclosedString, 1, 6, "", "字符串没结束");
At("  ", JsonErrorCode.Empty, 1, 1, "", "空");
At("[1] // x", JsonErrorCode.Extra, 1, 5, "", "结尾的注释");
At("[1, // x\n2]", JsonErrorCode.Comment, 1, 5, "", "注释");
At("\"\\q\"", JsonErrorCode.BadEscape, 1, 2, "\\q", "转义");

// Unicode
Eq(JsonText.ToUnicode("中文a😀"), ("\\u4e2d\\u6587a\\ud83d\\ude00", 3), "转 Unicode");
Eq(JsonText.FromUnicode("\\u4e2d\\u6587a\\ud83d\\ude00"), ("中文a😀", 3), "转中文");
const string keep = "\\\\u4e2d \\u000a \\u0022 \\u005C \\ud83d \\u4e2";
Eq(JsonText.FromUnicode(keep), (keep, 0), "不该动的保留");
Eq(Fmt("{\"\\u540d\":\"\\u4e2d\\u0022\"}", restore: true), "{\n  \"名\": \"中\\u0022\"\n}", "格式化时还原");
Eq(Compact("[\"\\u4e2d\"]"), "[\"\\u4e2d\"]", "不还原时照原样");

// 转义
const string raw = "{\"a\":\"换行\n制表\t反斜杠\\\"}\u0001";
Eq(JsonText.Escape(raw).Text, "{\\\"a\\\":\\\"换行\\n制表\\t反斜杠\\\\\\\"}\\u0001", "转义");
Eq(JsonText.Unescape(JsonText.Escape(raw).Text, out _).Text, raw, "往返");
Eq(JsonText.Unescape("\"" + JsonText.Escape(raw).Text + "\"", out _).Text, raw, "带外层引号");
Eq((JsonText.Unescape("C:\\x\\q", out int kept), kept), (("C:\\x\\q", 0), 2), "认不出的保留");
Eq(JsonText.Unescape("a\\", out _).Text, "a\\", "落单的反斜杠");
Eq(JsonText.Nested("\"{\\\"a\\\":1}\""), "{\"a\":1}", "整段转义过的 JSON");
Eq(JsonText.Nested("{\\\"a\\\":[1]}"), "{\"a\":[1]}", "没有外层引号");
Eq(JsonText.Nested("{\"a\":\"\\\"x\\\"\"}"), null, "不是整段转义");
Eq(JsonText.Nested("\"\\\"hi\\\"\""), null, "转义过的普通文字");
Eq(JsonText.Run("\"{\\\"a\\\":1}\"", JsonMode.Format).Nested, "{\"a\":1}", "格式化时给出去转义的入口");
Eq(JsonText.Run("\"hi\"", JsonMode.Format).Text, "\"hi\"", "单个字符串照常");

// 像不像 JSON
foreach (var s in new[] { "{\"a\":1}", "[1,2]", "{}", "\"{\\\"a\\\":1}\"", "{\\\"a\\\":1}", "中文 \\u4e2d", "{\"a\":1,}", "{a:1}", "[\n  {\"a\": 1}\n]", "[ 1, 2 ]" }) Eq(JsonText.Looks(s), true, s);
foreach (var s in new[] { null, "", " ", "\"", "{", "你好", "[提醒] 明天开会", "[图片]", "{name}", "https://example.com/?a=[1]", "abc", "[INFO] a, b [x]", "[ 提醒, 明天 ]", "D:\\undo\\x" }) Eq(JsonText.Looks(s), false, s ?? "null");
Eq(JsonText.PlainUnicode("错误：\\u4e2d") && !JsonText.PlainUnicode("{\"a\":\"\\u4e2d\"}") && !JsonText.PlainUnicode("错误"), true, "只带 Unicode 的普通文字");

// 大文本
var big = "[" + string.Join(",", Enumerable.Range(0, 60000).Select(i => $"{{\"id\":{i},\"name\":\"\\u4e2d\\u6587{i}\",\"tags\":[1,2,3]}}")) + "]";
var watch = Stopwatch.StartNew();
Eq(Compact(Fmt(big, restore: true), true), Compact(big, true), "大文本往返");
long run = watch.ElapsedMilliseconds;
Eq(run < 3000, true, "大文本用时");
watch.Restart();
for (int i = 0; i < 200; i++) JsonText.Looks(big);
Eq(watch.ElapsedMilliseconds < 1000, true, "判断像不像 JSON 要快");
using (var cancel = new CancellationTokenSource())
{
    cancel.Cancel();
    bool stopped = false;
    try { JsonText.Run(big, JsonMode.Format, token: cancel.Token); } catch (OperationCanceledException) { stopped = true; }
    Eq(stopped, true, "可以取消");
}
Console.WriteLine($"PASS json assertions={checks} big={big.Length / 1024}KB roundtrip={run}ms");
