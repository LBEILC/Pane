using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pane.Contracts;
using Pane.Settings;

namespace Pane.Services.Translation;

internal sealed record AzureText(string Text);
internal sealed record DeepLText(string[] text, string target_lang, string? source_lang);
internal sealed record LibreText(JsonElement q, string source, string target, string? api_key);

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AzureText[]))]
[JsonSerializable(typeof(DeepLText))]
[JsonSerializable(typeof(LibreText))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(string))]
internal partial class TranslationJson : JsonSerializerContext { }

internal sealed class OnlineTranslation(HttpClient client, TranslationSettings options, string? key, SemaphoreSlim youdao)
{
    TranslationVendor Vendor => options.Vendor;
    string Language(string code, bool target) => (Vendor, code) switch
    {
        (TranslationVendor.Azure, "zh") => "zh-Hans",
        (TranslationVendor.Youdao, "zh") => "zh-CHS",
        (TranslationVendor.DeepL, "zh") => target ? "ZH-HANS" : "ZH",
        (TranslationVendor.DeepL, "en") => target ? "EN-US" : "EN",
        (TranslationVendor.DeepL, "ja") => "JA",
        (_, "zh" or "en" or "ja") => code,
        _ => throw new TranslationException(TranslationProblem.Unsupported)
    };

    internal async Task<TranslationBatchResult> Translate(TranslationRequest request, TranslationProvider provider, CancellationToken ct)
    {
        string target = Language(request.Target, true);
        string? source = request.Source == null ? null : Language(request.Source, false);
        int countLimit = Vendor switch { TranslationVendor.Azure => 1000, TranslationVendor.Youdao => 1, TranslationVendor.DeepL => 50, _ => 50 };
        // DeepL 按实际序列化的 UTF-8 正文计量，包含两端括号、逗号和转义。
        int limit = Vendor switch { TranslationVendor.Azure => 50000, TranslationVendor.Youdao => 5000, TranslationVendor.DeepL => 128 * 1024, _ => int.MaxValue };
        int overhead = Vendor == TranslationVendor.DeepL ? JsonSerializer.SerializeToUtf8Bytes(new DeepLText([], target, source), TranslationJson.Default.DeepLText).Length : 0;
        var results = new List<TranslatedItem>(request.Items.Count);
        var batch = new List<TranslationItem>();
        TranslationException? firstFailure = null;
        TranslationException? terminalFailure = null;
        string? detected = null;
        bool scalar = false;

        async Task SendBatch(IReadOnlyList<TranslationItem> items, bool single)
        {
            ct.ThrowIfCancellationRequested();
            if (terminalFailure is { } failed)
            {
                foreach (var item in items) results.Add(new(item.Id, null, failed.Problem));
                return;
            }
            try
            {
                var texts = items.Select(i => i.Text).ToArray();
                var response = await Send(texts, source, target, single, ct).ConfigureAwait(false);
                if (response.Text.Length != items.Count || response.Text.Any(string.IsNullOrWhiteSpace))
                    throw new TranslationException(TranslationProblem.Mismatch);
                detected ??= response.Language;
                for (int i = 0; i < items.Count; i++) results.Add(new(items[i].Id, response.Text[i]));
            }
            catch (TranslationException e) when (Vendor == TranslationVendor.Libre && !single && e.Code is "400" or "422")
            {
                scalar = true;
                foreach (var item in items) await SendBatch([item], true).ConfigureAwait(false);
            }
            catch (TranslationException e)
            {
                firstFailure ??= e;
                if (e.Problem is TranslationProblem.Credential or TranslationProblem.Quota or TranslationProblem.RateLimited or TranslationProblem.Network) terminalFailure = e;
                foreach (var item in items) results.Add(new(item.Id, null, e.Problem));
            }
        }
        async Task Flush()
        {
            if (batch.Count == 0) return;
            if (scalar) foreach (var item in batch) await SendBatch([item], true).ConfigureAwait(false);
            else await SendBatch(batch, Vendor == TranslationVendor.Libre && batch.Count == 1).ConfigureAwait(false);
            batch.Clear();
        }
        long size = overhead;
        foreach (var item in request.Items)
        {
            ct.ThrowIfCancellationRequested();
            int cost = Vendor == TranslationVendor.DeepL ? JsonSerializer.SerializeToUtf8Bytes(item.Text, TranslationJson.Default.String).Length : item.Text.EnumerateRunes().Count();
            if (batch.Count == countLimit || size + cost + (Vendor == TranslationVendor.DeepL && batch.Count > 0 ? 1 : 0) > limit)
            {
                await Flush().ConfigureAwait(false);
                size = overhead;
            }
            if ((long)overhead + cost > limit)
            {
                firstFailure ??= new(TranslationProblem.TooLong);
                results.Add(new(item.Id, null, TranslationProblem.TooLong));
                continue;
            }
            if (Vendor == TranslationVendor.DeepL && batch.Count > 0) size++;
            batch.Add(item);
            size += cost;
        }
        await Flush().ConfigureAwait(false);
        if (firstFailure != null && results.All(r => r.Problem != null)) throw firstFailure;
        return new(results, provider, detected);
    }

    HttpRequestMessage Message(string[] texts, string? source, string target, bool single)
    {
        static HttpRequestMessage Json(string address, byte[] bytes)
        {
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new("application/json");
            return new(HttpMethod.Post, address) { Content = content };
        }
        switch (Vendor)
        {
            case TranslationVendor.Azure:
                var azure = Json("https://api.cognitive.microsofttranslator.com/translate?api-version=3.0&to=" + target + (source == null ? "" : "&from=" + source),
                    JsonSerializer.SerializeToUtf8Bytes(texts.Select(s => new AzureText(s)).ToArray(), TranslationJson.Default.AzureTextArray));
                azure.Headers.Add("Ocp-Apim-Subscription-Key", key);
                if (options.AzureRegion is { Length: > 0 } and not "global") azure.Headers.Add("Ocp-Apim-Subscription-Region", options.AzureRegion);
                return azure;
            case TranslationVendor.DeepL:
                var host = key!.EndsWith(":fx", StringComparison.Ordinal) ? "api-free.deepl.com" : "api.deepl.com";
                var deepl = Json("https://" + host + "/v2/translate", JsonSerializer.SerializeToUtf8Bytes(new DeepLText(texts, target, source), TranslationJson.Default.DeepLText));
                deepl.Headers.Authorization = new AuthenticationHeaderValue("DeepL-Auth-Key", key);
                return deepl;
            case TranslationVendor.Libre:
                var q = single ? JsonSerializer.SerializeToElement(texts[0], TranslationJson.Default.String)
                    : JsonSerializer.SerializeToElement(texts, TranslationJson.Default.StringArray);
                var url = options.LibreUrl!.TrimEnd('/');
                if (!url.EndsWith("/translate", StringComparison.Ordinal)) url += "/translate";
                return Json(url, JsonSerializer.SerializeToUtf8Bytes(new LibreText(q, source ?? "auto", target, key), TranslationJson.Default.LibreText));
            default:
                var salt = Guid.NewGuid().ToString("N");
                var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
                var text = texts[0];
                var input = text.Length <= 20 ? text : text[..10] + text.Length.ToString(CultureInfo.InvariantCulture) + text[^10..];
                var sign = SHA256.HashData(Encoding.UTF8.GetBytes(options.YoudaoAppId + input + salt + time + key));
                return new(HttpMethod.Post, "https://openapi.youdao.com/api")
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["q"] = text, ["from"] = source ?? "auto", ["to"] = target, ["appKey"] = options.YoudaoAppId!,
                        ["salt"] = salt, ["curtime"] = time, ["signType"] = "v3", ["sign"] = Convert.ToHexStringLower(sign)
                    })
                };
        }
    }

    async Task<(string[] Text, string? Language)> Send(string[] texts, string? source, string target, bool single, CancellationToken ct)
    {
        if (Vendor == TranslationVendor.Youdao) await youdao.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                using var message = Message(texts, source, target, single);
                using var response = await client.SendAsync(message, ct).ConfigureAwait(false);
                try
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        int status = (int)response.StatusCode;
                        var problem = status switch
                        {
                            401 or 403 => TranslationProblem.Credential, 402 or 456 => TranslationProblem.Quota,
                            429 => TranslationProblem.RateLimited, 413 => TranslationProblem.TooLong, 408 or 504 => TranslationProblem.Network,
                            _ => TranslationProblem.Other
                        };
                        if (Vendor == TranslationVendor.Azure && status is 400 or 403)
                        {
                            try
                            {
                                using var error = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
                                if (error.RootElement.TryGetProperty("error", out var body) && body.TryGetProperty("code", out var code) &&
                                    code.TryGetInt32(out int number)) problem = number switch
                                    {
                                        403001 => TranslationProblem.Quota,
                                        400003 or 400019 or 400023 or 400035 or 400036 => TranslationProblem.Unsupported,
                                        400050 or 400072 or 400077 => TranslationProblem.TooLong,
                                        _ => problem
                                    };
                            }
                            catch (Exception e) when (e is JsonException or InvalidOperationException) { }
                        }
                        throw new TranslationException(problem, code: status.ToString(CultureInfo.InvariantCulture));
                    }
                    using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
                    return Parse(json.RootElement);
                }
                catch (TranslationException e) when (e.Problem == TranslationProblem.RateLimited && attempt == 0)
                {
                    var retry = response.Headers.RetryAfter;
                    var delay = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromSeconds(1);
                    // 等待期间可以随用户取消、切服务或停用能力立即中止。
                    while (delay > TimeSpan.FromDays(1))
                    {
                        await Task.Delay(TimeSpan.FromDays(1), ct).ConfigureAwait(false);
                        delay -= TimeSpan.FromDays(1);
                    }
                    if (delay > TimeSpan.Zero) await Task.Delay(delay, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TranslationException(TranslationProblem.Network); }
        catch (FormatException) { throw new TranslationException(TranslationProblem.Credential); }
        catch (HttpRequestException) { throw new TranslationException(TranslationProblem.Network); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException)
        { throw new TranslationException(TranslationProblem.Mismatch); }
        finally { if (Vendor == TranslationVendor.Youdao) youdao.Release(); }
    }

    (string[], string?) Parse(JsonElement root)
    {
        static string? PaneLanguage(string? language) => language?.ToLowerInvariant().Split('-')[0] switch
        { "zh" => "zh", "en" => "en", "ja" => "ja", _ => null };
        static string? LanguageOf(JsonElement item, string property) =>
            item.TryGetProperty(property, out var value) ? PaneLanguage(value.GetString()) : null;
        switch (Vendor)
        {
            case TranslationVendor.Azure:
                var rows = root.EnumerateArray().ToArray();
                return (rows.Select(x => x.GetProperty("translations")[0].GetProperty("text").GetString()!).ToArray(),
                    rows.Length > 0 && rows[0].TryGetProperty("detectedLanguage", out var detected) ? LanguageOf(detected, "language") : null);
            case TranslationVendor.DeepL:
                var translations = root.GetProperty("translations").EnumerateArray().ToArray();
                return (translations.Select(x => x.GetProperty("text").GetString()!).ToArray(),
                    translations.Length == 0 ? null : LanguageOf(translations[0], "detected_source_language"));
            case TranslationVendor.Libre:
                var value = root.GetProperty("translatedText");
                return (value.ValueKind == JsonValueKind.String ? [value.GetString()!] : value.EnumerateArray().Select(x => x.GetString()!).ToArray(), null);
            default:
                var code = root.GetProperty("errorCode").GetString();
                if (code != "0") throw new TranslationException(code switch
                {
                    "102" => TranslationProblem.Unsupported, "103" => TranslationProblem.TooLong, "401" => TranslationProblem.Quota,
                    "108" or "110" or "111" or "202" or "203" or "205" or "206" or "207" => TranslationProblem.Credential,
                    "411" or "412" => TranslationProblem.RateLimited, _ => TranslationProblem.Other
                }, code: code is { Length: <= 6 } && code.All(char.IsAsciiDigit) ? code : null);
                return ([string.Join('\n', root.GetProperty("translation").EnumerateArray().Select(x => x.GetString()))],
                    root.TryGetProperty("l", out var language) ? PaneLanguage(language.GetString()?.Split('2')[0]) : null);
        }
    }
}
