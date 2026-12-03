using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DesktopSearch;

internal enum TranslateTargetLanguage
{
    Auto,
    SimplifiedChinese,
    English,
    Japanese,
    Korean
}

internal enum TranslateChannelMode
{
    Auto,
    DeepSeekOnly,
    FreeOnly
}

internal readonly record struct TranslationResult(
    bool Success,
    string TranslatedText,
    string ProviderLabel,
    int ElapsedMs,
    string? ErrorMessage);

// 极速双通道 OCR 翻译引擎（v1.39.5 极速版）：
// 1. 已配置 DeepSeek / OpenAI 兼容 API 时：Auto 模式直连模型并强制关闭思考（thinking: disabled + reasoning_effort: none），
//    零思考延迟；多段支持并发逐段极速返回 + 截图时预热 TLS 连接，整体 ~1~2s 追平微信翻译。
// 2. 免密免费通道：Edge（2s 快速失败 + 10 分钟熔断防卡死）+ 有道移动 NMT（国内直连）+ MyMemory 兜底。
internal static partial class OcrTranslator
{
    private static readonly SocketsHttpHandler SharedHandler = new()
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        MaxConnectionsPerServer = 8,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    };

    private static readonly HttpClient FastHttp = new(SharedHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly HttpClient EdgeHttp = new(SharedHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(2.2) };
    private static readonly HttpClient FreeNmtHttp = new(SharedHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(4.5) };
    private static readonly HttpClient StreamingHttp = new(SharedHandler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

    private static readonly object EdgeStateLock = new();
    private static string? cachedEdgeToken;
    private static DateTimeOffset cachedEdgeTokenExpiresAt = DateTimeOffset.MinValue;
    private static DateTimeOffset edgeCircuitOpenUntil = DateTimeOffset.MinValue;

    private static readonly object PrewarmLock = new();
    private static DateTimeOffset lastTlsPrewarmAt = DateTimeOffset.MinValue;

    [GeneratedRegex(@"<ul\s+id=""translateResult""[^>]*>(.*?)</ul>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex YoudaoListRegex();

    [GeneratedRegex(@"<li[^>]*>(.*?)</li>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex YoudaoItemRegex();

    public static string GetTargetDisplayName(TranslateTargetLanguage target) => target switch
    {
        TranslateTargetLanguage.SimplifiedChinese => "简体中文",
        TranslateTargetLanguage.English => "English",
        TranslateTargetLanguage.Japanese => "日本語",
        TranslateTargetLanguage.Korean => "한국어",
        _ => "自动互译"
    };

    public static TranslateTargetLanguage ResolveEffectiveTarget(string sourceText, TranslateTargetLanguage requested)
    {
        if (requested != TranslateTargetLanguage.Auto)
            return requested;
        var cjkCount = 0;
        var letterCount = 0;
        foreach (var ch in sourceText)
        {
            if (ch >= 0x4E00 && ch <= 0x9FFF)
                cjkCount++;
            else if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z'))
                letterCount++;
        }
        return cjkCount >= Math.Max(2, letterCount / 3)
            ? TranslateTargetLanguage.English
            : TranslateTargetLanguage.SimplifiedChinese;
    }

    // 截图打开瞬间静默预热 HTTPS/TLS 连接池（不产生 API 费用、0 思考、下次点翻译省去 ~1.2s 冷握手）
    public static void PrewarmEndpoint(DeepSeekConfig? deepSeekConfig)
    {
        var now = DateTimeOffset.UtcNow;
        lock (PrewarmLock)
        {
            if (now - lastTlsPrewarmAt < TimeSpan.FromSeconds(45))
                return;
            lastTlsPrewarmAt = now;
        }

        if (deepSeekConfig is { IsConfigured: true })
        {
            var endpoint = deepSeekConfig.EndpointUrl;
            _ = Task.Run(async () =>
            {
                try
                {
                    var origin = new Uri(endpoint).GetLeftPart(UriPartial.Authority);
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    using var req = new HttpRequestMessage(HttpMethod.Head, origin);
                    using var _ = await FastHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                }
                catch { }
            });
            return;
        }

        PrewarmEdgeToken();
    }

    public static void PrewarmEdgeToken()
    {
        lock (EdgeStateLock)
        {
            var now = DateTimeOffset.UtcNow;
            if (now < edgeCircuitOpenUntil)
                return;
            if (!string.IsNullOrEmpty(cachedEdgeToken) && now < cachedEdgeTokenExpiresAt)
                return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await GetEdgeAuthTokenAsync(cts.Token);
            }
            catch { }
        });
    }

    public static async Task<(bool Success, string[] Paragraphs, string ProviderLabel, int ElapsedMs, string? ErrorMessage)> TranslateParagraphsAsync(
        IReadOnlyList<string> paragraphs,
        TranslateTargetLanguage requestedTarget,
        TranslateChannelMode channelMode,
        DeepSeekConfig? deepSeekConfig,
        CancellationToken ct,
        Action<int, string>? onParagraphTranslated = null)
    {
        if (paragraphs.Count == 0)
            return (false, [], "", 0, "没有可翻译的文字段落。");

        var sw = Stopwatch.StartNew();
        var joinedAll = string.Join("\n", paragraphs);
        var effectiveTarget = ResolveEffectiveTarget(joinedAll, requestedTarget);
        var canUseDeepSeek = deepSeekConfig is { IsConfigured: true } && channelMode != TranslateChannelMode.FreeOnly;

        // 表格/表单中常出现相同单元格（如重复职称），先去重翻译再按索引回填，既提速又保证译法完全一致
        var uniqueTexts = new List<string>(paragraphs.Count);
        var uniqueIndexMap = new Dictionary<string, int>(StringComparer.Ordinal);
        var origToUnique = new int[paragraphs.Count];
        var uniqueToOrigs = new List<List<int>>(paragraphs.Count);
        for (var i = 0; i < paragraphs.Count; i++)
        {
            var key = paragraphs[i];
            if (!uniqueIndexMap.TryGetValue(key, out var uIdx))
            {
                uIdx = uniqueTexts.Count;
                uniqueIndexMap[key] = uIdx;
                uniqueTexts.Add(key);
                uniqueToOrigs.Add([i]);
            }
            else
            {
                uniqueToOrigs[uIdx].Add(i);
            }
            origToUnique[i] = uIdx;
        }

        void DispatchUniqueReady(int uIdx, string translated)
        {
            if (onParagraphTranslated is null || uIdx < 0 || uIdx >= uniqueToOrigs.Count)
                return;
            foreach (var origIdx in uniqueToOrigs[uIdx])
                onParagraphTranslated(origIdx, translated);
        }

        string[] ExpandUnique(string[] uniqueResults)
        {
            var expanded = new string[paragraphs.Count];
            for (var i = 0; i < paragraphs.Count; i++)
                expanded[i] = uniqueResults[origToUnique[i]];
            return expanded;
        }

        // 1. 已配置 DeepSeek 且非 FreeOnly：直连模型并强制关闭思考（thinking: disabled + reasoning_effort: none）
        //    多段并发翻译（最多 4 路并发），每段完成即刻回调上屏，告别 4~25s 死等 Edge 与思考延迟！
        if (canUseDeepSeek)
        {
            var dsRes = await TranslateParagraphsWithDeepSeekFastAsync(
                uniqueTexts,
                effectiveTarget,
                deepSeekConfig!,
                DispatchUniqueReady,
                ct);
            if (dsRes.Success)
            {
                sw.Stop();
                return (true, ExpandUnique(dsRes.Paragraphs), dsRes.ProviderLabel, (int)sw.ElapsedMilliseconds, null);
            }
            if (channelMode == TranslateChannelMode.DeepSeekOnly || ct.IsCancellationRequested)
            {
                sw.Stop();
                return (false, [], dsRes.ProviderLabel, (int)sw.ElapsedMilliseconds, dsRes.ErrorMessage);
            }
        }

        // 2. 免密通道：Edge（2s 快速失败 + 熔断保护）
        if (channelMode != TranslateChannelMode.DeepSeekOnly && !IsEdgeCircuitOpen())
        {
            var edgeBatch = await TryTranslateBatchWithEdgeAsync(uniqueTexts, effectiveTarget, ct);
            if (edgeBatch.Success)
            {
                for (var i = 0; i < edgeBatch.Paragraphs.Length; i++)
                    DispatchUniqueReady(i, edgeBatch.Paragraphs[i]);
                sw.Stop();
                return (true, ExpandUnique(edgeBatch.Paragraphs), "Edge 极速翻译", (int)sw.ElapsedMilliseconds, null);
            }
        }

        // 3. 国内直连免密兜底：有道移动 NMT + MyMemory（并发逐段）
        var fallback = await TranslateParagraphsWithFreeFallbackAsync(uniqueTexts, effectiveTarget, DispatchUniqueReady, ct);
        sw.Stop();
        return (fallback.Success, fallback.Success ? ExpandUnique(fallback.Paragraphs) : [], fallback.ProviderLabel, (int)sw.ElapsedMilliseconds, fallback.ErrorMessage);
    }

    private static async Task<(bool Success, string[] Paragraphs, string ProviderLabel, string? ErrorMessage)> TranslateParagraphsWithDeepSeekFastAsync(
        IReadOnlyList<string> paragraphs,
        TranslateTargetLanguage target,
        DeepSeekConfig cfg,
        Action<int, string>? onParagraphTranslated,
        CancellationToken ct)
    {
        var label = $"{cfg.EffectiveModel} · 无思考";

        // 单段直接非流式快速返回
        if (paragraphs.Count == 1)
        {
            var r = await TryTranslateWithDeepSeekAsync(paragraphs[0], target, cfg, onStreamUpdate: null, useStream: false, ct);
            if (r.Success)
            {
                onParagraphTranslated?.Invoke(0, r.TranslatedText);
                return (true, [r.TranslatedText], label, null);
            }
            return (false, [], label, r.ErrorMessage);
        }

        // 2~8 段：4 路并发独立无思考请求，多段同时解码，总耗时≈单段耗时（~0.9~1.4s）且逐段实时上屏！
        if (paragraphs.Count <= 8)
        {
            using var sem = new SemaphoreSlim(4);
            var results = new string[paragraphs.Count];
            var okCount = 0;
            string? firstErr = null;

            var tasks = Enumerable.Range(0, paragraphs.Count).Select(async idx =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    var r = await TryTranslateWithDeepSeekAsync(paragraphs[idx], target, cfg, onStreamUpdate: null, useStream: false, ct);
                    if (r.Success)
                    {
                        results[idx] = r.TranslatedText;
                        Interlocked.Increment(ref okCount);
                        onParagraphTranslated?.Invoke(idx, r.TranslatedText);
                    }
                    else
                    {
                        results[idx] = paragraphs[idx];
                        Interlocked.CompareExchange(ref firstErr, r.ErrorMessage, null);
                    }
                }
                finally
                {
                    sem.Release();
                }
            });

            await Task.WhenAll(tasks);
            return okCount > 0
                ? (true, results, label, null)
                : (false, [], label, firstErr ?? "AI 翻译失败");
        }

        // >8 段：拆成最多 4 个并发小批次（每批用 <<<SEG>>> 分隔），兼顾速度与限流安全
        var batchSize = (int)Math.Ceiling(paragraphs.Count / 4.0);
        var batches = new List<(int StartIndex, List<string> Items)>();
        for (var start = 0; start < paragraphs.Count; start += batchSize)
        {
            var slice = new List<string>(batchSize);
            for (var k = start; k < Math.Min(paragraphs.Count, start + batchSize); k++)
                slice.Add(paragraphs[k]);
            batches.Add((start, slice));
        }

        var merged = new string[paragraphs.Count];
        var batchOkCount = 0;
        string? batchErr = null;
        var targetName = GetTargetPromptName(target);

        await Task.WhenAll(batches.Select(async batch =>
        {
            if (batch.Items.Count == 1)
            {
                var r = await TryTranslateWithDeepSeekAsync(batch.Items[0], target, cfg, null, false, ct);
                if (r.Success)
                {
                    merged[batch.StartIndex] = r.TranslatedText;
                    Interlocked.Increment(ref batchOkCount);
                    onParagraphTranslated?.Invoke(batch.StartIndex, r.TranslatedText);
                }
                else
                {
                    merged[batch.StartIndex] = batch.Items[0];
                    Interlocked.CompareExchange(ref batchErr, r.ErrorMessage, null);
                }
                return;
            }

            const string sep = "\n<<<SEG>>>\n";
            var prompt = string.Join(sep, batch.Items);
            var sysPrompt = $"你是极速截图翻译引擎。输入含 {batch.Items.Count} 段文本，段间由 <<<SEG>>> 分隔。请分别精准翻译为{targetName}，严格保留 {batch.Items.Count - 1} 个 <<<SEG>>> 分隔符顺序输出，保留代码与网址，直接输出译文。";
            var res = await SendDeepSeekRequestAsync(cfg, sysPrompt, prompt, onStreamUpdate: null, useStream: false, ct);
            if (res.Success)
            {
                var parts = res.TranslatedText.Split("<<<SEG>>>", StringSplitOptions.None).Select(p => p.Trim()).ToArray();
                if (parts.Length == batch.Items.Count)
                {
                    for (var i = 0; i < parts.Length; i++)
                    {
                        merged[batch.StartIndex + i] = parts[i];
                        onParagraphTranslated?.Invoke(batch.StartIndex + i, parts[i]);
                    }
                    Interlocked.Add(ref batchOkCount, parts.Length);
                    return;
                }
            }

            // 批次分隔符错位时，对该小批降级逐段并发补齐
            foreach (var i in Enumerable.Range(0, batch.Items.Count))
            {
                if (ct.IsCancellationRequested)
                    break;
                var r = await TryTranslateWithDeepSeekAsync(batch.Items[i], target, cfg, null, false, ct);
                merged[batch.StartIndex + i] = r.Success ? r.TranslatedText : batch.Items[i];
                if (r.Success)
                {
                    Interlocked.Increment(ref batchOkCount);
                    onParagraphTranslated?.Invoke(batch.StartIndex + i, r.TranslatedText);
                }
                else
                {
                    Interlocked.CompareExchange(ref batchErr, r.ErrorMessage, null);
                }
            }
        }));

        return batchOkCount > 0
            ? (true, merged, label, null)
            : (false, [], label, batchErr ?? "AI 批量翻译失败");
    }

    private static async Task<(bool Success, string[] Paragraphs, string ProviderLabel, string? ErrorMessage)> TranslateParagraphsWithFreeFallbackAsync(
        IReadOnlyList<string> paragraphs,
        TranslateTargetLanguage target,
        Action<int, string>? onParagraphTranslated,
        CancellationToken ct)
    {
        using var sem = new SemaphoreSlim(3);
        var results = new string[paragraphs.Count];
        string provider = "";
        string? firstErr = null;
        var okCount = 0;

        var tasks = Enumerable.Range(0, paragraphs.Count).Select(async idx =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var r = await TryTranslateFreeNmtAsync(paragraphs[idx], target, ct);
                if (r.Success)
                {
                    results[idx] = r.TranslatedText;
                    provider = r.ProviderLabel;
                    Interlocked.Increment(ref okCount);
                    onParagraphTranslated?.Invoke(idx, r.TranslatedText);
                }
                else
                {
                    results[idx] = paragraphs[idx];
                    Interlocked.CompareExchange(ref firstErr, r.ErrorMessage, null);
                }
            }
            finally
            {
                sem.Release();
            }
        });

        await Task.WhenAll(tasks);
        return okCount > 0
            ? (true, results, provider, null)
            : (false, [], provider, firstErr ?? "免费翻译暂不可用");
    }

    public static async Task<TranslationResult> TranslateAsync(
        string sourceText,
        TranslateTargetLanguage requestedTarget,
        TranslateChannelMode channelMode,
        DeepSeekConfig? deepSeekConfig,
        Action<string>? onStreamUpdate,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sourceText))
            return new TranslationResult(false, "", "", 0, "没有可翻译的文字内容。");

        var sw = Stopwatch.StartNew();
        var effectiveTarget = ResolveEffectiveTarget(sourceText, requestedTarget);
        var canUseDeepSeek = deepSeekConfig is { IsConfigured: true } && channelMode != TranslateChannelMode.FreeOnly;

        // 1. 已配置 DeepSeek 且非 FreeOnly：直接走无思考极速模式（支持 SSE 逐字流式）
        if (canUseDeepSeek)
        {
            var dsResult = await TryTranslateWithDeepSeekAsync(
                sourceText,
                effectiveTarget,
                deepSeekConfig!,
                onStreamUpdate,
                useStream: onStreamUpdate is not null,
                ct);
            if (dsResult.Success)
            {
                sw.Stop();
                return dsResult with { ElapsedMs = (int)sw.ElapsedMilliseconds };
            }
            if (channelMode == TranslateChannelMode.DeepSeekOnly || ct.IsCancellationRequested)
            {
                sw.Stop();
                return dsResult with { ElapsedMs = (int)sw.ElapsedMilliseconds };
            }
        }

        // 2. 免密免费通道：Edge（带快速熔断）-> 有道移动 NMT -> MyMemory
        if (!ct.IsCancellationRequested && !IsEdgeCircuitOpen())
        {
            var edgeResult = await TryTranslateWithEdgeAsync(sourceText, effectiveTarget, ct);
            if (edgeResult.Success)
            {
                sw.Stop();
                onStreamUpdate?.Invoke(edgeResult.TranslatedText);
                return edgeResult with { ProviderLabel = "Edge 极速翻译", ElapsedMs = (int)sw.ElapsedMilliseconds };
            }
        }

        if (!ct.IsCancellationRequested)
        {
            var freeResult = await TryTranslateFreeNmtAsync(sourceText, effectiveTarget, ct);
            sw.Stop();
            if (freeResult.Success)
            {
                onStreamUpdate?.Invoke(freeResult.TranslatedText);
                return freeResult with { ElapsedMs = (int)sw.ElapsedMilliseconds };
            }
            return freeResult with { ElapsedMs = (int)sw.ElapsedMilliseconds };
        }

        sw.Stop();
        return new TranslationResult(false, "", "", (int)sw.ElapsedMilliseconds, "已取消翻译");
    }

    private static string GetTargetPromptName(TranslateTargetLanguage target) => target switch
    {
        TranslateTargetLanguage.English => "地道、自然、专业的英文",
        TranslateTargetLanguage.Japanese => "自然地道的日语",
        TranslateTargetLanguage.Korean => "自然地道的韩语",
        _ => "流畅、准确、自然的简体中文"
    };

    private static Task<TranslationResult> TryTranslateWithDeepSeekAsync(
        string sourceText,
        TranslateTargetLanguage target,
        DeepSeekConfig config,
        Action<string>? onStreamUpdate,
        bool useStream,
        CancellationToken ct)
    {
        var targetPromptName = GetTargetPromptName(target);
        var sysPrompt = $"你是极速精准的桌面截图翻译引擎。将输入精准翻译为{targetPromptName}，保留原有段落换行、序号、代码标识符与网址，直接输出译文，不要解释或加多余引号。";
        return SendDeepSeekRequestAsync(config, sysPrompt, sourceText, onStreamUpdate, useStream, ct);
    }

    private static async Task<TranslationResult> SendDeepSeekRequestAsync(
        DeepSeekConfig config,
        string systemPrompt,
        string userPrompt,
        Action<string>? onStreamUpdate,
        bool useStream,
        CancellationToken ct)
    {
        // 强制关闭思考（thinking: disabled + reasoning_effort: none），避免 deepseek-flash / R1 白白思考数秒
        var jsonWithNoThink = BuildDeepSeekPayloadJson(config, systemPrompt, userPrompt, useStream, includeNoThinkParams: true);
        var url = config.EndpointUrl;
        var res = await DispatchDeepSeekAsync(config, url, jsonWithNoThink, onStreamUpdate, useStream, ct);

        // 兼容部分第三方 OpenAI 中转站不支持 thinking/reasoning_effort 字段（返回 400/422）：自动去字段重试一次
        if (!res.Success && (res.ErrorMessage?.Contains(" 400") == true || res.ErrorMessage?.Contains(" 422") == true))
        {
            var plainJson = BuildDeepSeekPayloadJson(config, systemPrompt, userPrompt, useStream, includeNoThinkParams: false);
            res = await DispatchDeepSeekAsync(config, url, plainJson, onStreamUpdate, useStream, ct);
        }

        if (!res.Success && res.ErrorMessage?.Contains(" 404") == true &&
            !url.Contains("/v1/", StringComparison.OrdinalIgnoreCase) &&
            url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            var v1Url = url[..^"/chat/completions".Length] + "/v1/chat/completions";
            res = await DispatchDeepSeekAsync(config, v1Url, jsonWithNoThink, onStreamUpdate, useStream, ct);
        }

        return res;
    }

    private static string BuildDeepSeekPayloadJson(
        DeepSeekConfig config,
        string systemPrompt,
        string userPrompt,
        bool useStream,
        bool includeNoThinkParams)
    {
        var payload = new Dictionary<string, object>
        {
            ["model"] = config.EffectiveModel,
            ["stream"] = useStream,
            ["temperature"] = 0.1,
            ["messages"] = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userPrompt }
            }
        };
        if (includeNoThinkParams)
        {
            payload["thinking"] = new { type = "disabled" };
            payload["reasoning_effort"] = "none";
        }
        return JsonSerializer.Serialize(payload);
    }

    private static Task<TranslationResult> DispatchDeepSeekAsync(
        DeepSeekConfig config,
        string url,
        string jsonPayload,
        Action<string>? onStreamUpdate,
        bool useStream,
        CancellationToken ct)
    {
        return useStream
            ? SendDeepSeekStreamAsync(config, url, jsonPayload, onStreamUpdate, ct)
            : SendDeepSeekNonStreamAsync(config, url, jsonPayload, ct);
    }

    private static async Task<TranslationResult> SendDeepSeekNonStreamAsync(
        DeepSeekConfig config,
        string url,
        string jsonPayload,
        CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiKey.Trim());
            req.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

            using var resp = await FastHttp.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var errBody = await resp.Content.ReadAsStringAsync(ct);
                var snippet = errBody.Length > 120 ? errBody[..120] : errBody;
                return new TranslationResult(false, "", config.EffectiveModel, 0, $"AI 翻译接口返回 {(int)resp.StatusCode}：{snippet}");
            }

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
                return new TranslationResult(false, "", config.EffectiveModel, 0, "AI 模型未返回译文内容。");

            var firstChoice = choices[0];
            var rawContent = firstChoice.ValueKind == JsonValueKind.Object &&
                             firstChoice.TryGetProperty("message", out var msgEl) &&
                             msgEl.ValueKind == JsonValueKind.Object &&
                             msgEl.TryGetProperty("content", out var contentEl) &&
                             contentEl.ValueKind == JsonValueKind.String
                ? (contentEl.GetString() ?? "")
                : "";
            var sb = new StringBuilder(rawContent.Length);
            var insideThink = false;
            AppendFilteringThinkTags(sb, rawContent, ref insideThink);
            var finalText = sb.ToString().Trim();
            if (finalText.Length == 0)
                return new TranslationResult(false, "", config.EffectiveModel, 0, "AI 模型未返回译文内容。");

            return new TranslationResult(true, finalText, $"{config.EffectiveModel} · 无思考", 0, null);
        }
        catch (OperationCanceledException)
        {
            return new TranslationResult(false, "", config.EffectiveModel, 0, "已取消翻译");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or UriFormatException or InvalidOperationException or KeyNotFoundException)
        {
            return new TranslationResult(false, "", config.EffectiveModel, 0, $"AI 翻译请求失败：{error.Message}");
        }
    }

    private static async Task<TranslationResult> SendDeepSeekStreamAsync(
        DeepSeekConfig config,
        string url,
        string jsonPayload,
        Action<string>? onStreamUpdate,
        CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiKey.Trim());
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            req.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

            using var resp = await StreamingHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var errBody = await resp.Content.ReadAsStringAsync(ct);
                var snippet = errBody.Length > 120 ? errBody[..120] : errBody;
                return new TranslationResult(false, "", config.EffectiveModel, 0, $"AI 翻译接口返回 {(int)resp.StatusCode}：{snippet}");
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            var sb = new StringBuilder();
            var insideThink = false;
            var lastPushTick = Environment.TickCount64;

            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null)
                    break;
                if (!line.StartsWith("data:", StringComparison.Ordinal))
                    continue;
                var data = line[5..].Trim();
                if (data.Length == 0 || data == "[DONE]")
                    continue;

                try
                {
                    using var doc = JsonDocument.Parse(data);
                    if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                        continue;
                    var first = choices[0];
                    if (first.TryGetProperty("delta", out var delta) &&
                        delta.TryGetProperty("content", out var contentEl) &&
                        contentEl.ValueKind == JsonValueKind.String)
                    {
                        var chunk = contentEl.GetString();
                        if (!string.IsNullOrEmpty(chunk))
                        {
                            AppendFilteringThinkTags(sb, chunk, ref insideThink);
                            var now = Environment.TickCount64;
                            if (now - lastPushTick >= 35)
                            {
                                lastPushTick = now;
                                onStreamUpdate?.Invoke(sb.ToString());
                            }
                        }
                    }
                }
                catch (JsonException) { }
            }

            var finalText = sb.ToString().Trim();
            if (finalText.Length == 0)
                return new TranslationResult(false, "", config.EffectiveModel, 0, "AI 模型未返回译文内容。");

            onStreamUpdate?.Invoke(finalText);
            return new TranslationResult(true, finalText, $"{config.EffectiveModel} · 无思考", 0, null);
        }
        catch (OperationCanceledException)
        {
            return new TranslationResult(false, "", config.EffectiveModel, 0, "已取消翻译");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or UriFormatException)
        {
            return new TranslationResult(false, "", config.EffectiveModel, 0, $"AI 翻译请求失败：{error.Message}");
        }
    }

    private static void AppendFilteringThinkTags(StringBuilder sb, string chunk, ref bool insideThink)
    {
        var text = chunk;
        while (text.Length > 0)
        {
            if (insideThink)
            {
                var endIdx = text.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
                if (endIdx < 0)
                    return;
                insideThink = false;
                text = text[(endIdx + 8)..];
            }
            else
            {
                var startIdx = text.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
                if (startIdx < 0)
                {
                    sb.Append(text);
                    return;
                }
                if (startIdx > 0)
                    sb.Append(text[..startIdx]);
                insideThink = true;
                text = text[(startIdx + 7)..];
            }
        }
    }

    private static bool IsEdgeCircuitOpen()
    {
        lock (EdgeStateLock)
            return DateTimeOffset.UtcNow < edgeCircuitOpenUntil;
    }

    private static void TripEdgeCircuit()
    {
        lock (EdgeStateLock)
        {
            cachedEdgeToken = null;
            cachedEdgeTokenExpiresAt = DateTimeOffset.MinValue;
            edgeCircuitOpenUntil = DateTimeOffset.UtcNow.AddMinutes(10);
        }
    }

    private static async Task<(bool Success, string[] Paragraphs, string? ErrorMessage)> TryTranslateBatchWithEdgeAsync(
        IReadOnlyList<string> paragraphs,
        TranslateTargetLanguage target,
        CancellationToken ct)
    {
        try
        {
            var toCode = target switch
            {
                TranslateTargetLanguage.English => "en",
                TranslateTargetLanguage.Japanese => "ja",
                TranslateTargetLanguage.Korean => "ko",
                _ => "zh-Hans"
            };
            var body = JsonSerializer.Serialize(paragraphs.Select(p => new { Text = p }).ToArray());

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var token = await GetEdgeAuthTokenAsync(ct);
                if (string.IsNullOrWhiteSpace(token))
                    return (false, [], "Edge 翻译凭证暂不可用");

                using var req = new HttpRequestMessage(
                    HttpMethod.Post,
                    $"https://api-edge.cognitive.microsofttranslator.com/translate?from=&to={toCode}&api-version=3.0&includeSentenceLength=false");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
                req.Content = new StringContent(body, Encoding.UTF8, "application/json");

                using var resp = await EdgeHttp.SendAsync(req, ct);
                if ((int)resp.StatusCode == 401)
                {
                    InvalidateEdgeToken();
                    if (attempt == 0)
                        continue;
                    TripEdgeCircuit();
                    return (false, [], "Edge 翻译令牌已过期");
                }
                if (!resp.IsSuccessStatusCode)
                {
                    TripEdgeCircuit();
                    return (false, [], $"Edge 翻译返回 {(int)resp.StatusCode}");
                }

                var respJson = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(respJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() != paragraphs.Count)
                    return (false, [], "批量翻译结果数量不匹配");

                var output = new string[paragraphs.Count];
                for (var i = 0; i < paragraphs.Count; i++)
                {
                    var item = doc.RootElement[i];
                    if (item.ValueKind == JsonValueKind.Object &&
                        item.TryGetProperty("translations", out var translations) &&
                        translations.ValueKind == JsonValueKind.Array &&
                        translations.GetArrayLength() > 0 &&
                        translations[0].ValueKind == JsonValueKind.Object &&
                        translations[0].TryGetProperty("text", out var textEl) &&
                        textEl.ValueKind == JsonValueKind.String)
                    {
                        output[i] = (textEl.GetString() ?? paragraphs[i]).Trim();
                    }
                    else
                    {
                        output[i] = paragraphs[i];
                    }
                }
                return (true, output, null);
            }
            return (false, [], "Edge 翻译暂不可用");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (false, [], "已取消翻译");
        }
        catch (Exception error) when (error is TaskCanceledException or HttpRequestException or IOException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            TripEdgeCircuit();
            return (false, [], $"Edge 翻译暂不可用：{error.Message}");
        }
    }

    private static async Task<TranslationResult> TryTranslateWithEdgeAsync(
        string sourceText,
        TranslateTargetLanguage target,
        CancellationToken ct)
    {
        try
        {
            var token = await GetEdgeAuthTokenAsync(ct);
            if (string.IsNullOrWhiteSpace(token))
                return new TranslationResult(false, "", "Edge 翻译", 0, "无法获取 Edge 翻译凭证。");

            var toCode = target switch
            {
                TranslateTargetLanguage.English => "en",
                TranslateTargetLanguage.Japanese => "ja",
                TranslateTargetLanguage.Korean => "ko",
                _ => "zh-Hans"
            };

            var chunks = SplitIntoChunks(sourceText, 2400);
            var translatedParts = new List<string>(chunks.Count);

            foreach (var chunk in chunks)
            {
                var chunkTranslated = false;
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    var curToken = attempt == 0 ? token : await GetEdgeAuthTokenAsync(ct);
                    if (string.IsNullOrWhiteSpace(curToken))
                        return new TranslationResult(false, "", "Edge 翻译", 0, "无法获取 Edge 翻译凭证。");
                    token = curToken;

                    using var req = new HttpRequestMessage(
                        HttpMethod.Post,
                        $"https://api-edge.cognitive.microsofttranslator.com/translate?from=&to={toCode}&api-version=3.0&includeSentenceLength=false");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
                    var body = JsonSerializer.Serialize(new[] { new { Text = chunk } });
                    req.Content = new StringContent(body, Encoding.UTF8, "application/json");

                    using var resp = await EdgeHttp.SendAsync(req, ct);
                    if ((int)resp.StatusCode == 401)
                    {
                        InvalidateEdgeToken();
                        if (attempt == 0)
                            continue;
                        TripEdgeCircuit();
                        return new TranslationResult(false, "", "Edge 翻译", 0, "Edge 翻译令牌已过期。");
                    }
                    if (!resp.IsSuccessStatusCode)
                    {
                        TripEdgeCircuit();
                        return new TranslationResult(false, "", "Edge 翻译", 0, $"Edge 翻译接口返回 {(int)resp.StatusCode}");
                    }

                    var respJson = await resp.Content.ReadAsStringAsync(ct);
                    using var doc = JsonDocument.Parse(respJson);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array &&
                        doc.RootElement.GetArrayLength() > 0 &&
                        doc.RootElement[0].ValueKind == JsonValueKind.Object &&
                        doc.RootElement[0].TryGetProperty("translations", out var translations) &&
                        translations.ValueKind == JsonValueKind.Array &&
                        translations.GetArrayLength() > 0 &&
                        translations[0].ValueKind == JsonValueKind.Object &&
                        translations[0].TryGetProperty("text", out var textEl) &&
                        textEl.ValueKind == JsonValueKind.String)
                    {
                        translatedParts.Add(textEl.GetString() ?? "");
                    }
                    chunkTranslated = true;
                    break;
                }
                if (!chunkTranslated)
                    return new TranslationResult(false, "", "Edge 翻译", 0, "Edge 翻译暂不可用。");
            }

            var joined = string.Join(Environment.NewLine, translatedParts).Trim();
            return joined.Length > 0
                ? new TranslationResult(true, joined, "Edge 极速翻译", 0, null)
                : new TranslationResult(false, "", "Edge 极速翻译", 0, "未返回有效译文。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new TranslationResult(false, "", "Edge 翻译", 0, "已取消翻译");
        }
        catch (Exception error) when (error is TaskCanceledException or HttpRequestException or IOException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            TripEdgeCircuit();
            return new TranslationResult(false, "", "Edge 翻译", 0, $"Edge 翻译暂不可用：{error.Message}");
        }
    }

    private static async Task<string?> GetEdgeAuthTokenAsync(CancellationToken ct)
    {
        lock (EdgeStateLock)
        {
            var now = DateTimeOffset.UtcNow;
            if (now < edgeCircuitOpenUntil)
                return null;
            if (!string.IsNullOrEmpty(cachedEdgeToken) && now < cachedEdgeTokenExpiresAt)
                return cachedEdgeToken;
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://edge.microsoft.com/translate/auth");
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
            using var resp = await EdgeHttp.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                TripEdgeCircuit();
                return null;
            }
            var token = (await resp.Content.ReadAsStringAsync(ct)).Trim();
            if (string.IsNullOrEmpty(token))
            {
                TripEdgeCircuit();
                return null;
            }

            lock (EdgeStateLock)
            {
                cachedEdgeToken = token;
                cachedEdgeTokenExpiresAt = DateTimeOffset.UtcNow.AddMinutes(7);
            }
            return token;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch
        {
            TripEdgeCircuit();
            return null;
        }
    }

    private static void InvalidateEdgeToken()
    {
        lock (EdgeStateLock)
        {
            cachedEdgeToken = null;
            cachedEdgeTokenExpiresAt = DateTimeOffset.MinValue;
        }
    }

    private static async Task<TranslationResult> TryTranslateFreeNmtAsync(
        string sourceText,
        TranslateTargetLanguage target,
        CancellationToken ct)
    {
        var youdao = await TryTranslateWithYoudaoMobileAsync(sourceText, target, ct);
        if (youdao.Success || ct.IsCancellationRequested)
            return youdao;
        return await TryTranslateWithMyMemoryAsync(sourceText, target, ct);
    }

    private static string DetectSourceLangCode(string text)
    {
        var hanCount = 0;
        foreach (var ch in text)
        {
            if ((ch >= '\u3040' && ch <= '\u309F') || (ch >= '\u30A0' && ch <= '\u30FF') || (ch >= '\u31F0' && ch <= '\u31FF'))
                return "ja";
            if ((ch >= '\uAC00' && ch <= '\uD7AF') || (ch >= '\u1100' && ch <= '\u11FF') || (ch >= '\u3130' && ch <= '\u318F'))
                return "ko";
            if ((ch >= '\u4E00' && ch <= '\u9FFF') || (ch >= '\u3400' && ch <= '\u4DBF'))
                hanCount++;
        }
        return hanCount >= 2 ? "zh-CN" : "en";
    }

    // 国内直连免密免费通道：有道移动翻译
    private static async Task<TranslationResult> TryTranslateWithYoudaoMobileAsync(
        string sourceText,
        TranslateTargetLanguage target,
        CancellationToken ct)
    {
        try
        {
            var srcLang = DetectSourceLangCode(sourceText);
            if (srcLang != "zh-CN" && target is TranslateTargetLanguage.Japanese or TranslateTargetLanguage.Korean)
                return new TranslationResult(false, "", "有道免密翻译", 0, "该语向自动切换备用通道");
            var type = (srcLang, target) switch
            {
                ("zh-CN", TranslateTargetLanguage.English) => "ZH_CN2EN",
                ("zh-CN", TranslateTargetLanguage.Japanese) => "ZH_CN2JA",
                ("zh-CN", TranslateTargetLanguage.Korean) => "ZH_CN2KR",
                ("en", TranslateTargetLanguage.SimplifiedChinese) => "EN2ZH_CN",
                _ => "AUTO"
            };
            var chunks = SplitIntoChunks(sourceText, 1200);
            var outputs = new List<string>(chunks.Count);

            foreach (var chunk in chunks)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "https://m.youdao.com/translate");
                req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
                req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["inputtext"] = chunk,
                    ["type"] = type
                });
                using var resp = await FreeNmtHttp.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                    return new TranslationResult(false, "", "有道免密翻译", 0, $"有道翻译返回 {(int)resp.StatusCode}");

                var html = await resp.Content.ReadAsStringAsync(ct);
                var listMatch = YoudaoListRegex().Match(html);
                if (!listMatch.Success)
                    return new TranslationResult(false, "", "有道免密翻译", 0, "有道翻译未返回译文");

                var itemMatches = YoudaoItemRegex().Matches(listMatch.Groups[1].Value);
                var lines = new List<string>(itemMatches.Count);
                foreach (Match m in itemMatches)
                {
                    var decoded = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
                    if (decoded.Length > 0)
                        lines.Add(decoded);
                }
                if (lines.Count > 0)
                    outputs.Add(string.Join(Environment.NewLine, lines));
            }

            var joined = string.Join(Environment.NewLine, outputs).Trim();
            return joined.Length > 0
                ? new TranslationResult(true, joined, "有道免密翻译", 0, null)
                : new TranslationResult(false, "", "有道免密翻译", 0, "未返回有效译文");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new TranslationResult(false, "", "有道免密翻译", 0, "已取消翻译");
        }
        catch (Exception error) when (error is TaskCanceledException or HttpRequestException or IOException)
        {
            return new TranslationResult(false, "", "有道免密翻译", 0, $"有道翻译暂不可用：{error.Message}");
        }
    }

    private static async Task<TranslationResult> TryTranslateWithMyMemoryAsync(
        string sourceText,
        TranslateTargetLanguage target,
        CancellationToken ct)
    {
        try
        {
            var toCode = target switch
            {
                TranslateTargetLanguage.English => "en",
                TranslateTargetLanguage.Japanese => "ja",
                TranslateTargetLanguage.Korean => "ko",
                _ => "zh-CN"
            };
            var fromCode = DetectSourceLangCode(sourceText);
            if (fromCode == toCode)
                fromCode = toCode != "en" ? "en" : "zh-CN";
            var chunks = SplitIntoChunks(sourceText, 450);
            var parts = new List<string>(chunks.Count);

            foreach (var chunk in chunks)
            {
                var url = $"https://api.mymemory.translated.net/get?q={Uri.EscapeDataString(chunk)}&langpair={fromCode}|{toCode}";
                using var resp = await FreeNmtHttp.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode)
                    return new TranslationResult(false, "", "免费备用翻译", 0, $"备用翻译返回 {(int)resp.StatusCode}");
                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                var translated = doc.RootElement.ValueKind == JsonValueKind.Object &&
                                 doc.RootElement.TryGetProperty("responseData", out var respData) &&
                                 respData.ValueKind == JsonValueKind.Object &&
                                 respData.TryGetProperty("translatedText", out var transEl) &&
                                 transEl.ValueKind == JsonValueKind.String
                    ? transEl.GetString()
                    : null;
                if (!string.IsNullOrWhiteSpace(translated))
                    parts.Add(translated);
            }

            var joined = string.Join(Environment.NewLine, parts).Trim();
            return joined.Length > 0
                ? new TranslationResult(true, joined, "免费备用翻译", 0, null)
                : new TranslationResult(false, "", "免费备用翻译", 0, "网络翻译未返回内容，请检查网络连接。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new TranslationResult(false, "", "免费备用翻译", 0, "已取消翻译");
        }
        catch (Exception error) when (error is TaskCanceledException or HttpRequestException or IOException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return new TranslationResult(false, "", "免费备用翻译", 0, $"翻译失败：{error.Message}");
        }
    }

    private static List<string> SplitIntoChunks(string text, int maxLen)
    {
        maxLen = Math.Max(1, maxLen);
        if (text.Length <= maxLen)
            return [text];
        var lines = text.Split(["\r\n", "\n"], StringSplitOptions.None);
        var chunks = new List<string>();
        var current = new StringBuilder();
        var nlLen = Environment.NewLine.Length;
        foreach (var line in lines)
        {
            if (line.Length > maxLen)
            {
                if (current.Length > 0)
                {
                    chunks.Add(current.ToString());
                    current.Clear();
                }

                var offset = 0;
                while (offset < line.Length)
                {
                    if (line.Length - offset <= maxLen)
                    {
                        current.Append(line, offset, line.Length - offset);
                        break;
                    }

                    var minBreak = offset + (maxLen * 3) / 4;
                    var cutLen = maxLen;
                    for (var k = offset + maxLen - 1; k >= minBreak; k--)
                    {
                        if (char.IsWhiteSpace(line[k]) || char.IsPunctuation(line[k]))
                        {
                            cutLen = k - offset + 1;
                            break;
                        }
                    }

                    chunks.Add(line.Substring(offset, cutLen));
                    offset += cutLen;
                }
                continue;
            }

            if (current.Length > 0 && current.Length + line.Length + nlLen > maxLen)
            {
                chunks.Add(current.ToString());
                current.Clear();
            }
            if (current.Length > 0)
                current.AppendLine();
            current.Append(line);
        }
        if (current.Length > 0)
            chunks.Add(current.ToString());
        return chunks;
    }
}
