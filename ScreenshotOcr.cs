using System.Diagnostics;
using System.IO;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using SkiaSharp;

namespace DesktopSearch;

internal readonly record struct OcrRecognitionResult(
    bool Success,
    string Text,
    int LineCount,
    string? ErrorMessage,
    string EngineLabel = "",
    int ElapsedMs = 0,
    bool UsedFallback = false);

internal readonly record struct OcrParagraphBlock(
    Rect PixelBounds,
    string Text,
    double AvgLineHeightPx,
    Color BgColor,
    Color FgColor,
    int LineCount = 1,
    bool IsCentered = false,
    bool IsBold = false,
    double AvailableWidthPx = 0,
    int RowGroupIndex = 0);

internal readonly record struct OcrLayoutResult(
    bool Success,
    OcrParagraphBlock[] Paragraphs,
    string FullText,
    string EngineLabel,
    int ElapsedMs,
    string? ErrorMessage);

// 四层老电脑友好型双引擎离线 OCR：
// 1. 空闲自动释放：识别后 3 分钟无操作自动 Dispose ONNX Session，平时常驻内存归 0 MB
// 2. 硬件画像自适应：自动检测核数 / 内存 / AVX2，老电脑自动降档 ImgResize=960 + BelowNormal 线程防掉帧
// 3. 双引擎无缝兜底：主引擎 PaddleOCR PP-OCRv5 (ONNX)，异常/无 AVX2/超时/未下模型时自动降级 Windows 原生 OCR
// 4. 模型独立按需下载：模型存放在 %LocalAppData%\DesktopSearch\ocr-models\v5\，软件更新永不重复打包覆盖
internal static class ScreenshotOcr
{
    private static readonly TimeSpan IdleUnloadDelay = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan NeuralTimeout = TimeSpan.FromSeconds(10);

    private static readonly object EngineLock = new();
    private static RapidOcrNet.RapidOcr? cachedEngine;
    private static int cachedThreads;
    private static int activeNeuralInferences;
    private static bool pendingEngineUnload;
    private static readonly Timer IdleUnloadTimer = new(_ => UnloadCachedEngine(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    public static bool IsNeuralEngineLoaded
    {
        get
        {
            lock (EngineLock)
                return cachedEngine is not null;
        }
    }

    public static void UnloadCachedEngine()
    {
        var disposed = false;
        lock (EngineLock)
        {
            IdleUnloadTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            if (activeNeuralInferences > 0)
            {
                pendingEngineUnload = true;
                return;
            }

            pendingEngineUnload = false;
            if (cachedEngine is not null)
            {
                try { cachedEngine.Dispose(); } catch { }
                cachedEngine = null;
                cachedThreads = 0;
                disposed = true;
            }
        }

        if (disposed)
            ScheduleCompactGc();
    }

    private static void ScheduleCompactGc()
    {
        _ = Task.Run(() =>
        {
            try
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
            }
            catch { }
        });
    }

    public static Task<OcrLayoutResult> RecognizeLayoutAsync(
        BitmapSource source,
        OcrEngineMode mode = OcrEngineMode.Auto,
        CancellationToken cancellationToken = default)
    {
        var (rawBgra, rawW, rawH) = ExtractBgraPixels(source);
        var hardware = OcrModelManager.DetectHardwareProfile();
        var modelsInstalled = OcrModelManager.AreModelsInstalled();

        var wantNeural = mode switch
        {
            OcrEngineMode.System => false,
            OcrEngineMode.Neural => modelsInstalled,
            _ => modelsInstalled && hardware.SupportsAvx2
        };

        var nativePrepared = !wantNeural
            ? WindowsNativeOcr.PreparePixelsWithTransform(source)
            : ((byte[] Pixels, int Width, int Height, double Scale, int Pad)?)null;

        return Task.Run(async () =>
        {
            var sw = Stopwatch.StartNew();
            if (wantNeural)
            {
                var (ok, blocks, scaleUsed, tierLabel, err) = await TryDetectNeuralBlocksAsync(rawBgra, rawW, rawH, hardware, cancellationToken);
                if (ok)
                {
                    var paragraphs = BuildParagraphsFromBlocks(blocks, scaleUsed, rawBgra, rawW, rawH);
                    var fullText = string.Join(Environment.NewLine + Environment.NewLine, paragraphs.Select(p => p.Text));
                    sw.Stop();
                    return new OcrLayoutResult(true, paragraphs, fullText, tierLabel, (int)sw.ElapsedMilliseconds, null);
                }

                // 神经引擎超时或异常 -> 自动降级 Windows 原生坐标 OCR
                var fb = WindowsNativeOcr.PreparePixelsFromRawBgra(rawBgra, rawW, rawH);
                var (fbOk, fbBlocks, fbErr) = WindowsNativeOcr.RecognizeBlocks(fb.Pixels, fb.Width, fb.Height, 1.0, 0);
                sw.Stop();
                if (fbOk)
                {
                    var paragraphs = BuildParagraphsFromBlocks(fbBlocks, 1.0, rawBgra, rawW, rawH);
                    var fullText = string.Join(Environment.NewLine + Environment.NewLine, paragraphs.Select(p => p.Text));
                    return new OcrLayoutResult(true, paragraphs, fullText, "系统轻量兜底", (int)sw.ElapsedMilliseconds, null);
                }
                return new OcrLayoutResult(false, [], "", tierLabel, (int)sw.ElapsedMilliseconds, err ?? fbErr);
            }

            var prep = nativePrepared ?? (WindowsNativeOcr.PreparePixelsFromRawBgra(rawBgra, rawW, rawH) is var r ? (r.Pixels, r.Width, r.Height, 1.0, 0) : default);
            var (sysOk, sysBlocks, sysErr) = WindowsNativeOcr.RecognizeBlocks(prep.Pixels, prep.Width, prep.Height, prep.Scale, prep.Pad);
            sw.Stop();
            if (!sysOk)
                return new OcrLayoutResult(false, [], "", "系统轻量引擎", (int)sw.ElapsedMilliseconds, sysErr);
            var sysParas = BuildParagraphsFromBlocks(sysBlocks, 1.0, rawBgra, rawW, rawH);
            var sysText = string.Join(Environment.NewLine + Environment.NewLine, sysParas.Select(p => p.Text));
            return new OcrLayoutResult(true, sysParas, sysText, "系统轻量引擎", (int)sw.ElapsedMilliseconds, null);
        }, cancellationToken);
    }

    private static async Task<(bool Ok, List<PositionedBlock> Blocks, double ScaleUsed, string TierLabel, string? Error)> TryDetectNeuralBlocksAsync(
        byte[] bgraPixels,
        int width,
        int height,
        OcrHardwareProfile hardware,
        CancellationToken externalCt)
    {
        var prevPriority = Thread.CurrentThread.Priority;
        if (hardware.IsLegacyHardware)
        {
            try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; } catch { }
        }
        var tierLabel = hardware.IsLegacyHardware ? "PP-OCRv5 节能档" : "PP-OCRv5 高精度";

        RapidOcrNet.RapidOcr? engine = null;
        try
        {
            engine = AcquireNeuralEngine(hardware, out var initError);
            if (engine is null)
                return (false, [], 1.0, tierLabel, initError ?? "PP-OCRv5 未就绪");

            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var rawBitmap = new SKBitmap(info);
            Marshal.Copy(bgraPixels, 0, rawBitmap.GetPixels(), bgraPixels.Length);

            SKBitmap? scaledBitmap = null;
            var target = rawBitmap;
            double scaleUsed = 1.0;
            var maxSide = Math.Max(width, height);
            // 桌面截图本身为清晰 1:1 屏幕字体，仅对极小裁片(<360px)轻度放大，避免把正常选区放大 2.5 倍拖慢 DBNet CPU 推理
            var upscaleThreshold = hardware.IsLegacyHardware ? 280 : 360;
            var upscaleTarget = hardware.IsLegacyHardware ? 460.0 : 560.0;
            if (maxSide < upscaleThreshold)
            {
                var scale = Math.Min(1.75, upscaleTarget / maxSide);
                var sw = Math.Max(1, (int)Math.Round(width * scale));
                var sh = Math.Max(1, (int)Math.Round(height * scale));
                var resized = rawBitmap.Resize(
                    new SKImageInfo(sw, sh, SKColorType.Bgra8888, SKAlphaType.Premul),
                    new SKSamplingOptions(SKCubicResampler.CatmullRom));
                if (resized is not null)
                {
                    scaledBitmap = resized;
                    target = resized;
                    scaleUsed = sw / (double)width;
                }
            }

            try
            {
                var options = RapidOcrNet.RapidOcrOptions.Default with
                {
                    Padding = hardware.IsLegacyHardware ? 20 : 28,
                    ImgResize = Math.Min(hardware.RecommendedImgResize, 960),
                    DoAngle = false,
                    MostAngle = false,
                    BoxScoreThresh = 0.45f,
                    BoxThresh = 0.28f,
                    UnClipRatio = 1.65f,
                    TextScore = 0.35f
                };

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
                timeoutCts.CancelAfter(NeuralTimeout);
                var result = await engine.DetectAsync(target, options, progress: null, timeoutCts.Token);
                lock (EngineLock)
                {
                    if (!pendingEngineUnload)
                        IdleUnloadTimer.Change(IdleUnloadDelay, Timeout.InfiniteTimeSpan);
                }

                var list = new List<PositionedBlock>();
                if (result.TextBlocks is not null)
                {
                    foreach (var b in result.TextBlocks)
                    {
                        var txt = b.Text?.Trim() ?? "";
                        if (txt.Length == 0 || b.BoxPoints is not { Length: >= 4 } pts)
                            continue;
                        float minX = pts[0].X, maxX = pts[0].X, minY = pts[0].Y, maxY = pts[0].Y;
                        for (var i = 1; i < pts.Length; i++)
                        {
                            if (pts[i].X < minX) minX = pts[i].X;
                            if (pts[i].X > maxX) maxX = pts[i].X;
                            if (pts[i].Y < minY) minY = pts[i].Y;
                            if (pts[i].Y > maxY) maxY = pts[i].Y;
                        }
                        var h = Math.Max(4f, maxY - minY);
                        list.Add(new PositionedBlock(txt, minX, maxX, minY, maxY, (minY + maxY) * 0.5f, h));
                    }
                }
                return (true, list, scaleUsed, tierLabel, null);
            }
            finally
            {
                scaledBitmap?.Dispose();
            }
        }
        catch (OperationCanceledException) when (!externalCt.IsCancellationRequested)
        {
            return (false, [], 1.0, tierLabel, "PP-OCRv5 推理超时");
        }
        catch (Exception error)
        {
            return (false, [], 1.0, tierLabel, $"PP-OCRv5 识别异常：{error.Message}");
        }
        finally
        {
            if (engine is not null)
                ReleaseNeuralEngine();
            if (hardware.IsLegacyHardware)
            {
                try { Thread.CurrentThread.Priority = prevPriority; } catch { }
            }
        }
    }

    private sealed record VisualLineInfo(
        Rect Bounds,
        string Text,
        double Height,
        int RowIndex,
        bool HasRowSiblings,
        double NextSiblingLeftPx);

    private static bool LooksLikeKeyValueOrLabel(string text)
    {
        var t = text.Trim();
        if (t.Length == 0)
            return false;
        if (t.EndsWith('：') || t.EndsWith(':'))
            return true;
        var idx = t.IndexOfAny(['：', ':']);
        return idx >= 1 && idx <= 12 && !t.StartsWith("http", StringComparison.OrdinalIgnoreCase);
    }

    private static OcrParagraphBlock[] BuildParagraphsFromBlocks(
        List<PositionedBlock> rawBlocks,
        double scaleUsed,
        byte[] rawBgra,
        int rawW,
        int rawH)
    {
        if (rawBlocks.Count == 0)
            return [];

        var inv = scaleUsed > 0.01 ? 1.0 / scaleUsed : 1.0;
        var scaled = rawBlocks.Select(b =>
        {
            var x0 = (float)Math.Clamp(b.MinX * inv, 0, rawW);
            var x1 = (float)Math.Clamp(b.MaxX * inv, 0, rawW);
            var y0 = (float)Math.Clamp(b.MinY * inv, 0, rawH);
            var y1 = (float)Math.Clamp(b.MaxY * inv, 0, rawH);
            var h = Math.Max(4f, y1 - y0);
            return new PositionedBlock(b.Text, x0, x1, y0, y1, (y0 + y1) * 0.5f, h);
        }).ToList();

        scaled.Sort((a, b) => a.CenterY.CompareTo(b.CenterY));

        // 1. 同一水平视觉行分组，并按列间距切分多列单元格（保护表格 / 表单 / 键值列对齐不被粘成一坨）
        var rows = new List<List<PositionedBlock>>();
        foreach (var item in scaled)
        {
            List<PositionedBlock>? matched = null;
            foreach (var row in rows)
            {
                var refY = row.Average(x => x.CenterY);
                var refH = row.Average(x => x.Height);
                var overlap = Math.Min(item.MaxY, row.Max(x => x.MaxY)) - Math.Max(item.MinY, row.Min(x => x.MinY));
                if (Math.Abs(item.CenterY - refY) <= Math.Max(item.Height, refH) * 0.52f ||
                    overlap >= Math.Min(item.Height, refH) * 0.45f)
                {
                    matched = row;
                    break;
                }
            }
            if (matched is not null)
                matched.Add(item);
            else
                rows.Add([item]);
        }

        rows.Sort((a, b) => a.Average(x => x.CenterY).CompareTo(b.Average(x => x.CenterY)));

        var lines = new List<VisualLineInfo>(rows.Count);
        for (var rowIdx = 0; rowIdx < rows.Count; rowIdx++)
        {
            var row = rows[rowIdx];
            row.Sort((a, b) => a.MinX.CompareTo(b.MinX));

            // 当同一水平行内两块间距超过 1.15 倍行高（明显列间距），拆分为独立列单元格
            var colGroups = new List<List<PositionedBlock>> { new() { row[0] } };
            for (var i = 1; i < row.Count; i++)
            {
                var prev = row[i - 1];
                var cur = row[i];
                var gap = cur.MinX - prev.MaxX;
                var refH = Math.Max(prev.Height, cur.Height);
                var colGapThreshold = Math.Max(14f, refH * 1.15f);
                if (gap > colGapThreshold)
                    colGroups.Add([cur]);
                else
                    colGroups[^1].Add(cur);
            }

            var hasSiblings = colGroups.Count > 1;
            var rowSegments = new List<(Rect Bounds, string Text, double Height)>(colGroups.Count);
            foreach (var seg in colGroups)
            {
                var sb = new StringBuilder();
                double minX = double.MaxValue, minY = double.MaxValue, maxX = 0, maxY = 0;
                for (var i = 0; i < seg.Count; i++)
                {
                    var cur = seg[i];
                    if (i > 0)
                    {
                        var prev = seg[i - 1];
                        var gap = cur.MinX - prev.MaxX;
                        var charEst = Math.Max(6f, cur.Height * 0.55f);
                        if (gap > charEst * 0.45f || (NeedsSpaceBetween(prev.Text[^1], cur.Text[0]) && gap > 1f))
                            sb.Append(' ');
                    }
                    sb.Append(cur.Text);
                    minX = Math.Min(minX, cur.MinX);
                    minY = Math.Min(minY, cur.MinY);
                    maxX = Math.Max(maxX, cur.MaxX);
                    maxY = Math.Max(maxY, cur.MaxY);
                }
                var txt = sb.ToString().Trim();
                if (txt.Length > 0 && maxX > minX && maxY > minY)
                    rowSegments.Add((new Rect(minX, minY, maxX - minX, maxY - minY), txt, maxY - minY));
            }

            for (var s = 0; s < rowSegments.Count; s++)
            {
                var seg = rowSegments[s];
                var nextLeft = s + 1 < rowSegments.Count ? rowSegments[s + 1].Bounds.Left : rawW;
                lines.Add(new VisualLineInfo(seg.Bounds, seg.Text, seg.Height, rowIdx, hasSiblings, nextLeft));
            }
        }

        if (lines.Count == 0)
            return [];

        // 2. 仅将左对齐、同字号、非多列、非键值标签的紧凑正文行聚合成自然段落；表格/标题/表单行严格保留各自原位
        var paraGroups = new List<List<VisualLineInfo>> { new() { lines[0] } };
        for (var i = 1; i < lines.Count; i++)
        {
            var cur = lines[i];
            var curGroup = paraGroups[^1];
            var prev = curGroup[^1];
            var avgH = curGroup.Average(l => l.Height);
            var groupLeft = curGroup.Min(l => l.Bounds.Left);
            var groupRight = curGroup.Max(l => l.Bounds.Right);

            var vGap = cur.Bounds.Top - prev.Bounds.Bottom;
            var maxLineH = Math.Max(prev.Height, cur.Height);
            var minLineH = Math.Max(1.0, Math.Min(prev.Height, cur.Height));
            var heightRatio = maxLineH / minLineH;
            var leftDiff = Math.Abs(cur.Bounds.Left - groupLeft);
            var startsBullet = cur.Text.Length >= 2 &&
                (cur.Text[0] is '•' or '·' or '-' or '*' or '○' or '◦' ||
                 (char.IsDigit(cur.Text[0]) && cur.Text[1] is '.' or '、' or ')' or '）'));

            var prevStartsBullet = prev.Text.Length >= 2 &&
                (prev.Text[0] is '•' or '·' or '-' or '*' or '○' or '◦' ||
                 (char.IsDigit(prev.Text[0]) && prev.Text[1] is '.' or '、' or ')' or '）'));
            var prevEndedShort = curGroup.Count >= 2 &&
                prev.Bounds.Right < groupRight - avgH * 3.0;
            var maxLeftDiff = prevStartsBullet ? Math.Max(32, avgH * 1.6) : Math.Max(22, avgH * 1.1);

            var samePara =
                !prev.HasRowSiblings &&
                !cur.HasRowSiblings &&
                prev.RowIndex != cur.RowIndex &&
                !LooksLikeKeyValueOrLabel(cur.Text) &&
                vGap >= -minLineH * 0.35 &&
                vGap <= avgH * 0.85 &&
                heightRatio <= 1.55 &&
                !startsBullet &&
                !prevEndedShort &&
                leftDiff <= maxLeftDiff;

            if (samePara)
                curGroup.Add(cur);
            else
                paraGroups.Add([cur]);
        }

        // 3. 计算每个区块的边界、严格居中/标题加粗特征与可用水平空间，并从原图像素精准采样前背景色
        var allAvgHeights = paraGroups.Select(g => g.Average(l => l.Height)).OrderBy(x => x).ToArray();
        var globalMedianH = allAvgHeights.Length > 0 ? allAvgHeights[allAvgHeights.Length / 2] : 16.0;
        var allLefts = paraGroups.Select(g => g.Min(l => l.Bounds.Left)).ToArray();

        var result = new OcrParagraphBlock[paraGroups.Count];
        for (var i = 0; i < paraGroups.Count; i++)
        {
            var group = paraGroups[i];
            var left = group.Min(l => l.Bounds.Left);
            var top = group.Min(l => l.Bounds.Top);
            var right = group.Max(l => l.Bounds.Right);
            var bottom = group.Max(l => l.Bounds.Bottom);
            var bounds = new Rect(left, top, Math.Max(4, right - left), Math.Max(4, bottom - top));
            var avgH = group.Average(l => l.Height);
            var lineCount = group.Count;

            var sb = new StringBuilder();
            for (var j = 0; j < group.Count; j++)
            {
                var lineTxt = group[j].Text;
                if (j > 0 && sb.Length > 0)
                {
                    if (sb[^1] == '-' && lineTxt.Length > 0 && char.IsLetter(lineTxt[0]))
                        sb.Length--;
                    else if (NeedsSpaceBetween(sb[^1], lineTxt[0]) || (sb[^1] is ',' or '.' or ';' or ':' or ')' && lineTxt[0] <= 127))
                        sb.Append(' ');
                }
                sb.Append(lineTxt);
            }
            var mergedText = sb.ToString().Trim();

            var isCentered = false;
            var availableWidth = bounds.Width;
            if (lineCount == 1)
            {
                var seg = group[0];
                var centerX = (bounds.Left + bounds.Right) * 0.5;
                var leftMargin = bounds.Left;
                var rightMargin = rawW - bounds.Right;
                var startsWithPunctOrBullet = mergedText.Length > 0 &&
                    mergedText[0] is '•' or '·' or '-' or '*' or '(' or '（';
                var sharesLeftColumn = false;
                for (var other = 0; other < allLefts.Length; other++)
                {
                    if (other != i && Math.Abs(allLefts[other] - left) <= 20)
                    {
                        sharesLeftColumn = true;
                        break;
                    }
                }

                // 严格居中判定：左右留白均 >=12% 且基本对称、非标点/列表续行、且不与左对齐正文同列
                isCentered = !seg.HasRowSiblings &&
                             !startsWithPunctOrBullet &&
                             !sharesLeftColumn &&
                             leftMargin >= rawW * 0.12 &&
                             rightMargin >= rawW * 0.12 &&
                             Math.Abs(leftMargin - rightMargin) <= Math.Max(24, rawW * 0.08) &&
                             Math.Abs(centerX - rawW * 0.5) <= Math.Max(20, rawW * 0.06);

                if (isCentered)
                {
                    var halfSpan = Math.Max(bounds.Width * 0.5, Math.Min(centerX - 10, (rawW - centerX) - 10));
                    availableWidth = Math.Max(bounds.Width, halfSpan * 2);
                }
                else if (seg.NextSiblingLeftPx < rawW - 1)
                {
                    availableWidth = Math.Max(bounds.Width, seg.NextSiblingLeftPx - bounds.Left - 8);
                }
                else
                {
                    availableWidth = Math.Max(bounds.Width, rawW - bounds.Left - 10);
                }
            }
            else
            {
                // 多行正文段落也可适度利用右侧空白（不超过选区右缘）
                availableWidth = Math.Max(bounds.Width, rawW - bounds.Left - 10);
            }

            var (bg, fg, isDenseInk) = SampleBlockColors(rawBgra, rawW, rawH, bounds);
            // 仅真正的大号标题（行高 >=1.45× 正文中位行高且墨迹较粗）使用粗体，绝不对普通中文正文误判加粗
            var isBold = avgH >= Math.Max(26, globalMedianH * 1.45) && isDenseInk;
            result[i] = new OcrParagraphBlock(
                bounds,
                mergedText,
                avgH,
                bg,
                fg,
                lineCount,
                isCentered,
                isBold,
                availableWidth,
                group[0].RowIndex);
        }

        return result;
    }

    private static (Color Bg, Color Fg, bool IsBold) SampleBlockColors(byte[] bgra, int w, int h, Rect bounds)
    {
        var stride = w * 4;
        var x0 = Math.Clamp((int)Math.Floor(bounds.Left) - 3, 0, w - 1);
        var y0 = Math.Clamp((int)Math.Floor(bounds.Top) - 3, 0, h - 1);
        var x1 = Math.Clamp((int)Math.Ceiling(bounds.Right) + 3, 0, w - 1);
        var y1 = Math.Clamp((int)Math.Ceiling(bounds.Bottom) + 3, 0, h - 1);

        var borderR = new List<byte>(128);
        var borderG = new List<byte>(128);
        var borderB = new List<byte>(128);

        void SampleBorder(int px, int py)
        {
            var idx = py * stride + px * 4;
            if (idx + 2 >= bgra.Length) return;
            borderB.Add(bgra[idx]);
            borderG.Add(bgra[idx + 1]);
            borderR.Add(bgra[idx + 2]);
        }

        var stepX = Math.Max(1, (x1 - x0) / 40);
        var stepY = Math.Max(1, (y1 - y0) / 24);
        for (var x = x0; x <= x1; x += stepX) { SampleBorder(x, y0); SampleBorder(x, y1); }
        for (var y = y0; y <= y1; y += stepY) { SampleBorder(x0, y); SampleBorder(x1, y); }

        Color bg = Colors.White;
        if (borderR.Count > 0)
        {
            borderR.Sort(); borderG.Sort(); borderB.Sort();
            var mid = borderR.Count / 2;
            bg = Color.FromRgb(borderR[mid], borderG[mid], borderB[mid]);
        }

        // 在区块内部找与背景色差最大的文字墨迹像素，同时估算笔画密度以判断是否加粗标题
        var bgLuma = bg.R * 0.299 + bg.G * 0.587 + bg.B * 0.114;
        var inkCandidates = new List<(int Dist, byte R, byte G, byte B)>(256);
        var totalSamples = 0;
        var ix0 = Math.Clamp((int)Math.Floor(bounds.Left), 0, w - 1);
        var iy0 = Math.Clamp((int)Math.Floor(bounds.Top), 0, h - 1);
        var ix1 = Math.Clamp((int)Math.Ceiling(bounds.Right), 0, w - 1);
        var iy1 = Math.Clamp((int)Math.Ceiling(bounds.Bottom), 0, h - 1);
        var sx = Math.Max(1, (ix1 - ix0) / 48);
        var sy = Math.Max(1, (iy1 - iy0) / 32);

        for (var y = iy0; y <= iy1; y += sy)
        {
            for (var x = ix0; x <= ix1; x += sx)
            {
                var idx = y * stride + x * 4;
                if (idx + 2 >= bgra.Length) continue;
                totalSamples++;
                byte b = bgra[idx], g = bgra[idx + 1], r = bgra[idx + 2];
                var dist = Math.Abs(r - bg.R) + Math.Abs(g - bg.G) + Math.Abs(b - bg.B);
                if (dist >= 90)
                    inkCandidates.Add((dist, r, g, b));
            }
        }

        var inkRatio = totalSamples > 0 ? inkCandidates.Count / (double)totalSamples : 0;
        var isBold = (bounds.Height >= 22 && inkRatio >= 0.24) || inkRatio >= 0.30;

        Color fg = bgLuma >= 128 ? Color.FromRgb(0x1F, 0x23, 0x29) : Color.FromRgb(0xF3, 0xF4, 0xF6);
        if (inkCandidates.Count >= 4)
        {
            inkCandidates.Sort((a, b) => b.Dist.CompareTo(a.Dist));
            var take = Math.Max(3, inkCandidates.Count / 4);
            int sr = 0, sg = 0, sb = 0;
            for (var i = 0; i < take; i++)
            {
                sr += inkCandidates[i].R;
                sg += inkCandidates[i].G;
                sb += inkCandidates[i].B;
            }
            var sampledFg = Color.FromRgb((byte)(sr / take), (byte)(sg / take), (byte)(sb / take));
            var fgLuma = sampledFg.R * 0.299 + sampledFg.G * 0.587 + sampledFg.B * 0.114;
            if (Math.Abs(fgLuma - bgLuma) >= 75)
                fg = sampledFg;
        }

        return (bg, fg, isBold);
    }

    public static Task<OcrRecognitionResult> RecognizeAsync(
        BitmapSource source,
        OcrEngineMode mode = OcrEngineMode.Auto,
        CancellationToken cancellationToken = default)
    {
        // 在 UI 线程先提取原始像素与系统引擎预处理像素，后台线程纯内存推理
        var (rawBgra, rawW, rawH) = ExtractBgraPixels(source);
        var hardware = OcrModelManager.DetectHardwareProfile();
        var modelsInstalled = OcrModelManager.AreModelsInstalled();

        var wantNeural = mode switch
        {
            OcrEngineMode.System => false,
            OcrEngineMode.Neural => modelsInstalled,
            _ => modelsInstalled && hardware.SupportsAvx2
        };

        // 若需要系统引擎或可能触发降级兜底，先在调用线程备好高质量缩放像素
        var nativeInput = !wantNeural
            ? WindowsNativeOcr.PreparePixels(source)
            : ((byte[] Pixels, int Width, int Height)?)null;

        return Task.Run(async () =>
        {
            var sw = Stopwatch.StartNew();
            if (wantNeural)
            {
                var neuralResult = await TryRecognizeWithNeuralAsync(rawBgra, rawW, rawH, hardware, cancellationToken);
                if (neuralResult.Success)
                {
                    sw.Stop();
                    return neuralResult with { ElapsedMs = (int)sw.ElapsedMilliseconds };
                }

                // 神经网络异常 / 超时 / 老 CPU 不兼容：无缝降级到 Windows 原生引擎
                var fallbackPixels = WindowsNativeOcr.PreparePixelsFromRawBgra(rawBgra, rawW, rawH);
                var fallback = WindowsNativeOcr.RecognizePixels(fallbackPixels.Pixels, fallbackPixels.Width, fallbackPixels.Height);
                sw.Stop();
                if (fallback.Success)
                {
                    return fallback with
                    {
                        EngineLabel = "系统轻量兜底",
                        ElapsedMs = (int)sw.ElapsedMilliseconds,
                        UsedFallback = true
                    };
                }
                return neuralResult with { ElapsedMs = (int)sw.ElapsedMilliseconds };
            }

            var sysInput = nativeInput ?? WindowsNativeOcr.PreparePixelsFromRawBgra(rawBgra, rawW, rawH);
            var sysResult = WindowsNativeOcr.RecognizePixels(sysInput.Pixels, sysInput.Width, sysInput.Height);
            sw.Stop();
            var label = mode == OcrEngineMode.System
                ? "极速轻量 (系统)"
                : !modelsInstalled
                    ? "系统轻量 (未下高精度模型)"
                    : "系统轻量 (自动适配)";
            return sysResult with
            {
                EngineLabel = label,
                ElapsedMs = (int)sw.ElapsedMilliseconds,
                UsedFallback = mode != OcrEngineMode.System
            };
        }, cancellationToken);
    }

    private static (byte[] Pixels, int Width, int Height) ExtractBgraPixels(BitmapSource source)
    {
        var bgra = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var w = Math.Max(1, bgra.PixelWidth);
        var h = Math.Max(1, bgra.PixelHeight);
        var stride = w * 4;
        var pixels = new byte[stride * h];
        bgra.CopyPixels(pixels, stride, 0);
        return (pixels, w, h);
    }

    private static RapidOcrNet.RapidOcr? AcquireNeuralEngine(OcrHardwareProfile hardware, out string? initError)
    {
        lock (EngineLock)
        {
            var engine = EnsureNeuralEngine(hardware, out initError);
            if (engine is null)
                return null;
            pendingEngineUnload = false;
            activeNeuralInferences++;
            return engine;
        }
    }

    private static void ReleaseNeuralEngine()
    {
        var disposed = false;
        lock (EngineLock)
        {
            if (activeNeuralInferences > 0)
                activeNeuralInferences--;
            if (activeNeuralInferences == 0 && pendingEngineUnload)
            {
                if (cachedEngine is not null)
                {
                    try { cachedEngine.Dispose(); } catch { }
                    cachedEngine = null;
                    cachedThreads = 0;
                    disposed = true;
                }
                pendingEngineUnload = false;
            }
        }

        if (disposed)
            ScheduleCompactGc();
    }

    private static RapidOcrNet.RapidOcr? EnsureNeuralEngine(OcrHardwareProfile hardware, out string? error)
    {
        error = null;
        lock (EngineLock)
        {
            if (cachedEngine is not null && cachedThreads == hardware.RecommendedThreads)
            {
                IdleUnloadTimer.Change(IdleUnloadDelay, Timeout.InfiniteTimeSpan);
                return cachedEngine;
            }

            try
            {
                cachedEngine?.Dispose();
                cachedEngine = null;

                var engine = new RapidOcrNet.RapidOcr();
                using var sessionOpts = RapidOcrNet.RapidOcr.GetDefaultSessionOptions(hardware.RecommendedThreads);
                engine.InitModels(
                    OcrModelManager.DetPath,
                    OcrModelManager.ClsPath,
                    OcrModelManager.RecPath,
                    OcrModelManager.DictPath,
                    sessionOpts);

                cachedEngine = engine;
                cachedThreads = hardware.RecommendedThreads;
                IdleUnloadTimer.Change(IdleUnloadDelay, Timeout.InfiniteTimeSpan);
                return cachedEngine;
            }
            catch (Exception ex)
            {
                error = $"PP-OCRv5 初始化失败：{ex.Message}";
                return null;
            }
        }
    }

    private static async Task<OcrRecognitionResult> TryRecognizeWithNeuralAsync(
        byte[] bgraPixels,
        int width,
        int height,
        OcrHardwareProfile hardware,
        CancellationToken externalCt)
    {
        var prevPriority = Thread.CurrentThread.Priority;
        if (hardware.IsLegacyHardware)
        {
            try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; } catch { }
        }

        RapidOcrNet.RapidOcr? engine = null;
        try
        {
            engine = AcquireNeuralEngine(hardware, out var initError);
            if (engine is null)
                return new OcrRecognitionResult(false, "", 0, initError ?? "PP-OCRv5 未就绪");

            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var rawBitmap = new SKBitmap(info);
            Marshal.Copy(bgraPixels, 0, rawBitmap.GetPixels(), bgraPixels.Length);

            SKBitmap? scaledBitmap = null;
            var target = rawBitmap;
            var maxSide = Math.Max(width, height);
            var upscaleThreshold = hardware.IsLegacyHardware ? 460 : 960;
            var upscaleTarget = hardware.IsLegacyHardware ? 720.0 : 1100.0;
            if (maxSide < upscaleThreshold)
            {
                var scale = Math.Min(2.0, upscaleTarget / maxSide);
                var sw = Math.Max(1, (int)Math.Round(width * scale));
                var sh = Math.Max(1, (int)Math.Round(height * scale));
                var resized = rawBitmap.Resize(
                    new SKImageInfo(sw, sh, SKColorType.Bgra8888, SKAlphaType.Premul),
                    new SKSamplingOptions(SKCubicResampler.CatmullRom));
                if (resized is not null)
                {
                    scaledBitmap = resized;
                    target = resized;
                }
            }

            try
            {
                var options = RapidOcrNet.RapidOcrOptions.Default with
                {
                    Padding = hardware.IsLegacyHardware ? 36 : 48,
                    ImgResize = hardware.RecommendedImgResize,
                    DoAngle = false,
                    MostAngle = false,
                    BoxScoreThresh = 0.45f,
                    BoxThresh = 0.28f,
                    UnClipRatio = 1.65f,
                    TextScore = 0.35f
                };

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
                timeoutCts.CancelAfter(NeuralTimeout);

                // DetectAsync 内部会在每个 ONNX Kernel 边界检查取消标记，超时立刻中止释放 CPU
                var result = await engine.DetectAsync(target, options, progress: null, timeoutCts.Token);
                lock (EngineLock)
                {
                    if (!pendingEngineUnload)
                        IdleUnloadTimer.Change(IdleUnloadDelay, Timeout.InfiniteTimeSpan);
                }

                var lines = AssembleVisualLines(result.TextBlocks);
                var text = string.Join(Environment.NewLine, lines);
                var tierLabel = hardware.IsLegacyHardware ? "PP-OCRv5 节能档" : "PP-OCRv5 高精度";
                return new OcrRecognitionResult(true, text, lines.Count(l => l.Length > 0), null, tierLabel);
            }
            finally
            {
                scaledBitmap?.Dispose();
            }
        }
        catch (OperationCanceledException) when (!externalCt.IsCancellationRequested)
        {
            return new OcrRecognitionResult(false, "", 0, "PP-OCRv5 推理超时，已自动切换系统轻量引擎");
        }
        catch (Exception error)
        {
            return new OcrRecognitionResult(false, "", 0, $"PP-OCRv5 识别异常：{error.Message}");
        }
        finally
        {
            if (engine is not null)
                ReleaseNeuralEngine();
            if (hardware.IsLegacyHardware)
            {
                try { Thread.CurrentThread.Priority = prevPriority; } catch { }
            }
        }
    }

    private sealed record PositionedBlock(string Text, float MinX, float MaxX, float MinY, float MaxY, float CenterY, float Height);

    private static List<string> AssembleVisualLines(RapidOcrNet.TextBlock[]? blocks)
    {
        if (blocks is null || blocks.Length == 0)
            return [];

        var items = new List<PositionedBlock>(blocks.Length);
        foreach (var b in blocks)
        {
            var txt = b.Text?.Trim() ?? "";
            if (txt.Length == 0 || b.BoxPoints is not { Length: >= 4 } pts)
                continue;
            float minX = pts[0].X, maxX = pts[0].X, minY = pts[0].Y, maxY = pts[0].Y;
            for (var i = 1; i < pts.Length; i++)
            {
                if (pts[i].X < minX) minX = pts[i].X;
                if (pts[i].X > maxX) maxX = pts[i].X;
                if (pts[i].Y < minY) minY = pts[i].Y;
                if (pts[i].Y > maxY) maxY = pts[i].Y;
            }
            var h = Math.Max(4f, maxY - minY);
            items.Add(new PositionedBlock(txt, minX, maxX, minY, maxY, (minY + maxY) * 0.5f, h));
        }

        if (items.Count == 0)
            return [];

        items.Sort((a, b) => a.CenterY.CompareTo(b.CenterY));

        var rows = new List<List<PositionedBlock>>();
        foreach (var item in items)
        {
            List<PositionedBlock>? matchedRow = null;
            foreach (var row in rows)
            {
                var refY = row.Average(x => x.CenterY);
                var refH = row.Average(x => x.Height);
                var overlap = Math.Min(item.MaxY, row.Max(x => x.MaxY)) - Math.Max(item.MinY, row.Min(x => x.MinY));
                if (Math.Abs(item.CenterY - refY) <= Math.Max(item.Height, refH) * 0.52f ||
                    overlap >= Math.Min(item.Height, refH) * 0.45f)
                {
                    matchedRow = row;
                    break;
                }
            }
            if (matchedRow is not null)
                matchedRow.Add(item);
            else
                rows.Add([item]);
        }

        rows.Sort((a, b) => a.Average(x => x.CenterY).CompareTo(b.Average(x => x.CenterY)));

        var output = new List<string>(rows.Count);
        float? prevRowBottom = null;
        float prevRowHeight = 0f;
        foreach (var row in rows)
        {
            row.Sort((a, b) => a.MinX.CompareTo(b.MinX));
            var sb = new StringBuilder();
            var rowTop = row.Min(x => x.MinY);
            var rowBottom = row.Max(x => x.MaxY);
            var rowHeight = Math.Max(4f, rowBottom - rowTop);
            for (var i = 0; i < row.Count; i++)
            {
                var cur = row[i];
                if (i > 0)
                {
                    var prev = row[i - 1];
                    var gap = cur.MinX - prev.MaxX;
                    var charWidthEst = Math.Max(6f, cur.Height * 0.55f);
                    if (gap > charWidthEst * 0.45f ||
                        (NeedsSpaceBetween(prev.Text[^1], cur.Text[0]) && gap > 1f))
                        sb.Append(' ');
                }
                sb.Append(cur.Text);
            }
            var line = sb.ToString().Trim();
            if (line.Length > 0)
            {
                if (prevRowBottom is { } lastBottom)
                {
                    var vGap = rowTop - lastBottom;
                    var avgRowH = Math.Max(8f, (prevRowHeight + rowHeight) * 0.5f);
                    if (vGap > avgRowH * 0.95f)
                        output.Add("");
                }
                output.Add(line);
                prevRowBottom = rowBottom;
                prevRowHeight = rowHeight;
            }
        }

        return output;
    }

    private static bool NeedsSpaceBetween(char prev, char next)
    {
        if (char.IsWhiteSpace(prev) || char.IsWhiteSpace(next))
            return false;
        var prevAscii = prev <= 127 && (char.IsLetterOrDigit(prev) || prev == '/');
        var nextAscii = next <= 127 && (char.IsLetterOrDigit(next) || next == '.' || next == '/');
        return prevAscii && nextAscii;
    }

    // 零依赖 Windows 10/11 原生 WinRT OCR（0 MB 额外内存、极速毫秒级响应，用作老电脑轻量模式与无缝兜底）
    private static unsafe class WindowsNativeOcr
    {
        private const int BitmapPixelFormatBgra8 = 87;
        private const int BitmapAlphaModeIgnore = 2;
        private const int AsyncStatusStarted = 0;
        private const int AsyncStatusCompleted = 1;

        private static readonly Guid IidClosable = new("30D5A829-7FA4-4026-83BB-D75BAE4EA99E");
        private static readonly Guid IidAsyncInfo = new("00000036-0000-0000-C000-000000000046");
        private static readonly Guid IidCryptographicBufferStatics = new("320B7E22-3CB0-4CDF-8663-1D28910065EB");
        private static readonly Guid IidSoftwareBitmapStatics = new("DF0385DB-672F-4A9D-806E-C2442F343E86");
        private static readonly Guid IidOcrEngineStatics = new("5BFFA85A-3384-3540-9940-699120D428A8");

        [StructLayout(LayoutKind.Sequential)]
        private struct WinRtRect
        {
            public float X, Y, Width, Height;
        }

        public static (byte[] Pixels, int Width, int Height, double Scale, int Pad) PreparePixelsWithTransform(BitmapSource source)
        {
            const int maxDim = 2400;
            const int pad = 16;
            var srcW = Math.Max(1, source.PixelWidth);
            var srcH = Math.Max(1, source.PixelHeight);
            var maxSide = Math.Max(srcW, srcH);
            var scale = maxSide > maxDim - pad * 2
                ? (maxDim - pad * 2) / (double)maxSide
                : Math.Min(2.2, (maxDim - pad * 2) / (double)maxSide);

            var dstW = Math.Max(1, (int)Math.Round(srcW * scale));
            var dstH = Math.Max(1, (int)Math.Round(srcH * scale));
            var totalW = dstW + pad * 2;
            var totalH = dstH + pad * 2;

            var visual = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.Fant);
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, totalW, totalH));
                dc.DrawImage(source, new Rect(pad, pad, dstW, dstH));
            }

            var rtb = new RenderTargetBitmap(totalW, totalH, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            var bgra = new FormatConvertedBitmap(rtb, PixelFormats.Bgra32, null, 0);
            var stride = totalW * 4;
            var pixels = new byte[stride * totalH];
            bgra.CopyPixels(pixels, stride, 0);
            NormalizeGrayscaleAndInvertIfDark(pixels);
            return (pixels, totalW, totalH, dstW / (double)srcW, pad);
        }

        public static (byte[] Pixels, int Width, int Height) PreparePixels(BitmapSource source)
        {
            var r = PreparePixelsWithTransform(source);
            return (r.Pixels, r.Width, r.Height);
        }

        public static (bool Ok, List<PositionedBlock> Blocks, string? Error) RecognizeBlocks(
            byte[] pixels, int width, int height, double scale, int pad)
        {
            var roHr = RoInitialize(1);
            var needUninit = roHr is 0 or 1;
            IntPtr ocrStatics = IntPtr.Zero, engine = IntPtr.Zero, cryptoStatics = IntPtr.Zero;
            IntPtr buffer = IntPtr.Zero, sbStatics = IntPtr.Zero, softwareBitmap = IntPtr.Zero;
            IntPtr asyncOp = IntPtr.Zero, asyncInfo = IntPtr.Zero, ocrResult = IntPtr.Zero, linesView = IntPtr.Zero;

            try
            {
                var hr = GetActivationFactory("Windows.Media.Ocr.OcrEngine", IidOcrEngineStatics, out ocrStatics);
                if (hr < 0 || ocrStatics == IntPtr.Zero)
                    return (false, [], "系统 OCR 不可用");

                hr = ((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtbl(ocrStatics, 10))(ocrStatics, out engine);
                if (hr < 0 || engine == IntPtr.Zero)
                {
                    hr = ((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtbl(ocrStatics, 7))(ocrStatics, out var langsView);
                    if (hr >= 0 && langsView != IntPtr.Zero)
                    {
                        try
                        {
                            hr = ((delegate* unmanaged[Stdcall]<IntPtr, out uint, int>)GetVtbl(langsView, 7))(langsView, out var count);
                            if (hr >= 0 && count > 0 &&
                                ((delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)GetVtbl(langsView, 6))(langsView, 0, out var lang) >= 0 &&
                                lang != IntPtr.Zero)
                            {
                                try { ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)GetVtbl(ocrStatics, 9))(ocrStatics, lang, out engine); }
                                finally { ReleaseCom(lang); }
                            }
                        }
                        finally { ReleaseCom(langsView); }
                    }
                }
                if (engine == IntPtr.Zero)
                    return (false, [], "未检测到系统 OCR 语言包");

                if (GetActivationFactory("Windows.Security.Cryptography.CryptographicBuffer", IidCryptographicBufferStatics, out cryptoStatics) < 0 || cryptoStatics == IntPtr.Zero)
                    return (false, [], "无法初始化图像缓冲区");

                fixed (byte* pPixels = pixels)
                {
                    hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, byte*, out IntPtr, int>)GetVtbl(cryptoStatics, 9))(
                        cryptoStatics, (uint)pixels.Length, pPixels, out buffer);
                }
                if (hr < 0 || buffer == IntPtr.Zero)
                    return (false, [], "构建缓冲区失败");

                if (GetActivationFactory("Windows.Graphics.Imaging.SoftwareBitmap", IidSoftwareBitmapStatics, out sbStatics) < 0 || sbStatics == IntPtr.Zero)
                    return (false, [], "无法初始化系统图像接口");

                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, int, int, int, out IntPtr, int>)GetVtbl(sbStatics, 10))(
                    sbStatics, buffer, BitmapPixelFormatBgra8, width, height, BitmapAlphaModeIgnore, out softwareBitmap);
                if (hr < 0 || softwareBitmap == IntPtr.Zero)
                    return (false, [], "创建位图失败");

                if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)GetVtbl(engine, 6))(engine, softwareBitmap, out asyncOp) < 0 || asyncOp == IntPtr.Zero)
                    return (false, [], "启动 OCR 失败");

                if (QueryInterfaceCom(asyncOp, IidAsyncInfo, out asyncInfo) < 0 || asyncInfo == IntPtr.Zero)
                    return (false, [], "查询状态失败");

                var deadline = Environment.TickCount64 + 10_000;
                int status = AsyncStatusStarted;
                while (Environment.TickCount64 < deadline)
                {
                    if (((delegate* unmanaged[Stdcall]<IntPtr, out int, int>)GetVtbl(asyncInfo, 7))(asyncInfo, out status) < 0 || status != AsyncStatusStarted)
                        break;
                    Thread.Sleep(10);
                }
                if (status != AsyncStatusCompleted)
                    return (false, [], "系统 OCR 超时");

                if (((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtbl(asyncOp, 8))(asyncOp, out ocrResult) < 0 || ocrResult == IntPtr.Zero)
                    return (false, [], "读取结果失败");

                var blocks = new List<PositionedBlock>();
                var invScale = scale > 0.01 ? 1.0 / scale : 1.0;
                if (((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtbl(ocrResult, 6))(ocrResult, out linesView) >= 0 &&
                    linesView != IntPtr.Zero &&
                    ((delegate* unmanaged[Stdcall]<IntPtr, out uint, int>)GetVtbl(linesView, 7))(linesView, out var lineCount) >= 0)
                {
                    for (uint i = 0; i < lineCount; i++)
                    {
                        if (((delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)GetVtbl(linesView, 6))(linesView, i, out var linePtr) < 0 ||
                            linePtr == IntPtr.Zero)
                            continue;
                        try
                        {
                            var block = ExtractLineWithBounds(linePtr, invScale, pad);
                            if (block is not null)
                                blocks.Add(block);
                        }
                        finally { ReleaseCom(linePtr); }
                    }
                }
                return (true, blocks, null);
            }
            catch (Exception error)
            {
                return (false, [], $"系统 OCR 异常：{error.Message}");
            }
            finally
            {
                ReleaseCom(linesView);
                ReleaseCom(ocrResult);
                ReleaseCom(asyncInfo);
                ReleaseCom(asyncOp);
                CloseAndReleaseCom(softwareBitmap);
                ReleaseCom(sbStatics);
                ReleaseCom(buffer);
                ReleaseCom(cryptoStatics);
                ReleaseCom(engine);
                ReleaseCom(ocrStatics);
                if (needUninit) RoUninitialize();
            }
        }

        private static PositionedBlock? ExtractLineWithBounds(IntPtr linePtr, double invScale, int pad)
        {
            IntPtr wordsView = IntPtr.Zero;
            try
            {
                if (((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtbl(linePtr, 6))(linePtr, out wordsView) < 0 ||
                    wordsView == IntPtr.Zero)
                    return null;
                if (((delegate* unmanaged[Stdcall]<IntPtr, out uint, int>)GetVtbl(wordsView, 7))(wordsView, out var wordCount) < 0 || wordCount == 0)
                    return null;

                var sb = new StringBuilder();
                float minX = float.MaxValue, minY = float.MaxValue, maxX = 0, maxY = 0;
                var hasRect = false;

                for (uint i = 0; i < wordCount; i++)
                {
                    if (((delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)GetVtbl(wordsView, 6))(wordsView, i, out var wordPtr) < 0 ||
                        wordPtr == IntPtr.Zero)
                        continue;
                    try
                    {
                        // IOcrWord[6] = get_BoundingRect(out WinRtRect)
                        if (((delegate* unmanaged[Stdcall]<IntPtr, out WinRtRect, int>)GetVtbl(wordPtr, 6))(wordPtr, out var rect) >= 0 &&
                            rect.Width > 0 && rect.Height > 0)
                        {
                            var rx0 = (float)((rect.X - pad) * invScale);
                            var ry0 = (float)((rect.Y - pad) * invScale);
                            var rx1 = (float)((rect.X + rect.Width - pad) * invScale);
                            var ry1 = (float)((rect.Y + rect.Height - pad) * invScale);
                            minX = Math.Min(minX, rx0);
                            minY = Math.Min(minY, ry0);
                            maxX = Math.Max(maxX, rx1);
                            maxY = Math.Max(maxY, ry1);
                            hasRect = true;
                        }

                        if (((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtbl(wordPtr, 7))(wordPtr, out var hstr) >= 0 &&
                            hstr != IntPtr.Zero)
                        {
                            try
                            {
                                var token = HStringToManaged(hstr);
                                if (token.Length == 0) continue;
                                if (sb.Length > 0 && ShouldInsertSpace(sb[^1], token[0]))
                                    sb.Append(' ');
                                sb.Append(token);
                            }
                            finally { WindowsDeleteString(hstr); }
                        }
                    }
                    finally { ReleaseCom(wordPtr); }
                }

                var txt = sb.ToString().Trim();
                if (txt.Length == 0 || !hasRect)
                    return null;
                var h = Math.Max(4f, maxY - minY);
                return new PositionedBlock(txt, Math.Max(0, minX), Math.Max(1, maxX), Math.Max(0, minY), Math.Max(1, maxY), (minY + maxY) * 0.5f, h);
            }
            finally { ReleaseCom(wordsView); }
        }

        public static (byte[] Pixels, int Width, int Height) PreparePixelsFromRawBgra(byte[] raw, int w, int h)
        {
            var copy = (byte[])raw.Clone();
            NormalizeGrayscaleAndInvertIfDark(copy);
            return (copy, w, h);
        }

        // 转纯净灰度消除 ClearType 彩边干扰，深色底图自动反色（不做破坏细笔画的 RGB 锐化）
        private static void NormalizeGrayscaleAndInvertIfDark(byte[] pixels)
        {
            if (pixels.Length < 16)
                return;
            long lumaSum = 0;
            var totalPixels = pixels.Length / 4;
            var step = Math.Max(1, totalPixels / 2000);
            var sampled = 0;
            for (var p = 0; p < totalPixels; p += step)
            {
                var i = p * 4;
                lumaSum += (pixels[i + 2] * 299 + pixels[i + 1] * 587 + pixels[i] * 114) / 1000;
                sampled++;
            }
            var invert = sampled > 0 && (lumaSum / sampled) < 112;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                var g = (byte)((pixels[i + 2] * 299 + pixels[i + 1] * 587 + pixels[i] * 114) / 1000);
                if (invert) g = (byte)(255 - g);
                pixels[i] = g;
                pixels[i + 1] = g;
                pixels[i + 2] = g;
                pixels[i + 3] = 255;
            }
        }

        public static OcrRecognitionResult RecognizePixels(byte[] pixels, int width, int height)
        {
            var roHr = RoInitialize(1);
            var needUninit = roHr is 0 or 1;
            IntPtr ocrStatics = IntPtr.Zero, engine = IntPtr.Zero, cryptoStatics = IntPtr.Zero;
            IntPtr buffer = IntPtr.Zero, sbStatics = IntPtr.Zero, softwareBitmap = IntPtr.Zero;
            IntPtr asyncOp = IntPtr.Zero, asyncInfo = IntPtr.Zero, ocrResult = IntPtr.Zero, linesView = IntPtr.Zero;

            try
            {
                var hr = GetActivationFactory("Windows.Media.Ocr.OcrEngine", IidOcrEngineStatics, out ocrStatics);
                if (hr < 0 || ocrStatics == IntPtr.Zero)
                    return new OcrRecognitionResult(false, "", 0, "当前系统未启用 Windows 原生 OCR 组件。");

                hr = ((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtbl(ocrStatics, 10))(ocrStatics, out engine);
                if (hr < 0 || engine == IntPtr.Zero)
                {
                    hr = ((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtbl(ocrStatics, 7))(ocrStatics, out var langsView);
                    if (hr >= 0 && langsView != IntPtr.Zero)
                    {
                        try
                        {
                            hr = ((delegate* unmanaged[Stdcall]<IntPtr, out uint, int>)GetVtbl(langsView, 7))(langsView, out var count);
                            if (hr >= 0 && count > 0 &&
                                ((delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)GetVtbl(langsView, 6))(langsView, 0, out var lang) >= 0 &&
                                lang != IntPtr.Zero)
                            {
                                try
                                {
                                    ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)GetVtbl(ocrStatics, 9))(ocrStatics, lang, out engine);
                                }
                                finally { ReleaseCom(lang); }
                            }
                        }
                        finally { ReleaseCom(langsView); }
                    }
                }
                if (engine == IntPtr.Zero)
                    return new OcrRecognitionResult(false, "", 0, "未检测到可用的 Windows OCR 语言包，可下载 PP-OCRv5 高精度离线模型替代。");

                hr = GetActivationFactory("Windows.Security.Cryptography.CryptographicBuffer", IidCryptographicBufferStatics, out cryptoStatics);
                if (hr < 0 || cryptoStatics == IntPtr.Zero)
                    return new OcrRecognitionResult(false, "", 0, "无法初始化图像缓冲区。");

                fixed (byte* pPixels = pixels)
                {
                    hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, byte*, out IntPtr, int>)GetVtbl(cryptoStatics, 9))(
                        cryptoStatics, (uint)pixels.Length, pPixels, out buffer);
                }
                if (hr < 0 || buffer == IntPtr.Zero)
                    return new OcrRecognitionResult(false, "", 0, "构建 OCR 图像缓冲区失败。");

                hr = GetActivationFactory("Windows.Graphics.Imaging.SoftwareBitmap", IidSoftwareBitmapStatics, out sbStatics);
                if (hr < 0 || sbStatics == IntPtr.Zero)
                    return new OcrRecognitionResult(false, "", 0, "无法初始化系统图像接口。");

                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, int, int, int, out IntPtr, int>)GetVtbl(sbStatics, 10))(
                    sbStatics, buffer, BitmapPixelFormatBgra8, width, height, BitmapAlphaModeIgnore, out softwareBitmap);
                if (hr < 0 || softwareBitmap == IntPtr.Zero)
                    return new OcrRecognitionResult(false, "", 0, "创建 OCR 位图失败。");

                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)GetVtbl(engine, 6))(engine, softwareBitmap, out asyncOp);
                if (hr < 0 || asyncOp == IntPtr.Zero)
                    return new OcrRecognitionResult(false, "", 0, "启动系统 OCR 失败。");

                hr = QueryInterfaceCom(asyncOp, IidAsyncInfo, out asyncInfo);
                if (hr < 0 || asyncInfo == IntPtr.Zero)
                    return new OcrRecognitionResult(false, "", 0, "无法查询 OCR 状态。");

                var deadline = Environment.TickCount64 + 10_000;
                int status = AsyncStatusStarted;
                while (Environment.TickCount64 < deadline)
                {
                    hr = ((delegate* unmanaged[Stdcall]<IntPtr, out int, int>)GetVtbl(asyncInfo, 7))(asyncInfo, out status);
                    if (hr < 0 || status != AsyncStatusStarted)
                        break;
                    Thread.Sleep(10);
                }
                if (status != AsyncStatusCompleted)
                    return new OcrRecognitionResult(false, "", 0, "系统 OCR 识别超时。");

                hr = ((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtbl(asyncOp, 8))(asyncOp, out ocrResult);
                if (hr < 0 || ocrResult == IntPtr.Zero)
                    return new OcrRecognitionResult(false, "", 0, "读取 OCR 结果失败。");

                var outputLines = new List<string>();
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtbl(ocrResult, 6))(ocrResult, out linesView);
                if (hr >= 0 && linesView != IntPtr.Zero)
                {
                    hr = ((delegate* unmanaged[Stdcall]<IntPtr, out uint, int>)GetVtbl(linesView, 7))(linesView, out var lineCount);
                    if (hr >= 0)
                    {
                        for (uint i = 0; i < lineCount; i++)
                        {
                            if (((delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)GetVtbl(linesView, 6))(linesView, i, out var linePtr) < 0 ||
                                linePtr == IntPtr.Zero)
                                continue;
                            try
                            {
                                var formatted = ExtractLine(linePtr);
                                if (!string.IsNullOrWhiteSpace(formatted))
                                    outputLines.Add(formatted);
                            }
                            finally { ReleaseCom(linePtr); }
                        }
                    }
                }

                return new OcrRecognitionResult(true, string.Join(Environment.NewLine, outputLines), outputLines.Count, null);
            }
            catch (Exception error)
            {
                return new OcrRecognitionResult(false, "", 0, $"系统 OCR 异常：{error.Message}");
            }
            finally
            {
                ReleaseCom(linesView);
                ReleaseCom(ocrResult);
                ReleaseCom(asyncInfo);
                ReleaseCom(asyncOp);
                CloseAndReleaseCom(softwareBitmap);
                ReleaseCom(sbStatics);
                ReleaseCom(buffer);
                ReleaseCom(cryptoStatics);
                ReleaseCom(engine);
                ReleaseCom(ocrStatics);
                if (needUninit) RoUninitialize();
            }
        }

        private static string ExtractLine(IntPtr linePtr)
        {
            IntPtr wordsView = IntPtr.Zero;
            try
            {
                if (((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtbl(linePtr, 6))(linePtr, out wordsView) < 0 ||
                    wordsView == IntPtr.Zero)
                    return "";
                if (((delegate* unmanaged[Stdcall]<IntPtr, out uint, int>)GetVtbl(wordsView, 7))(wordsView, out var wordCount) < 0)
                    return "";

                var sb = new StringBuilder();
                for (uint i = 0; i < wordCount; i++)
                {
                    if (((delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)GetVtbl(wordsView, 6))(wordsView, i, out var wordPtr) < 0 ||
                        wordPtr == IntPtr.Zero)
                        continue;
                    try
                    {
                        if (((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtbl(wordPtr, 7))(wordPtr, out var hstr) >= 0 &&
                            hstr != IntPtr.Zero)
                        {
                            try
                            {
                                var token = HStringToManaged(hstr);
                                if (token.Length == 0) continue;
                                if (sb.Length > 0 && ShouldInsertSpace(sb[^1], token[0]))
                                    sb.Append(' ');
                                sb.Append(token);
                            }
                            finally { WindowsDeleteString(hstr); }
                        }
                    }
                    finally { ReleaseCom(wordPtr); }
                }
                return sb.ToString().Trim();
            }
            finally { ReleaseCom(wordsView); }
        }

        private static bool ShouldInsertSpace(char prev, char next)
        {
            if (char.IsWhiteSpace(prev) || char.IsWhiteSpace(next)) return false;
            if (IsCjk(prev) || IsCjk(next)) return false;
            if (prev is '/' or '\\' or ':' or '.' or '-' or '_' or '(' or '[' or '{' or '@' or '#' or '·') return false;
            if (next is '.' or ',' or ':' or ';' or '!' or '?' or ')' or ']' or '}' or '%' or '/' or '·') return false;
            return true;
        }

        private static bool IsCjk(char c) =>
            (c >= 0x4E00 && c <= 0x9FFF) || (c >= 0x3400 && c <= 0x4DBF) ||
            (c >= 0x3000 && c <= 0x303F) || (c >= 0xFF00 && c <= 0xFFEF);

        private static IntPtr GetVtbl(IntPtr comPtr, int index) => (*(IntPtr**)comPtr)[index];

        private static int GetActivationFactory(string className, Guid iid, out IntPtr factory)
        {
            factory = IntPtr.Zero;
            var hr = WindowsCreateString(className, (uint)className.Length, out var hstr);
            if (hr < 0 || hstr == IntPtr.Zero) return hr;
            try { return RoGetActivationFactory(hstr, ref iid, out factory); }
            finally { WindowsDeleteString(hstr); }
        }

        private static int QueryInterfaceCom(IntPtr comPtr, Guid iid, out IntPtr result)
        {
            result = IntPtr.Zero;
            if (comPtr == IntPtr.Zero) return unchecked((int)0x80004003);
            return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)GetVtbl(comPtr, 0))(
                comPtr, &iid, (IntPtr*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref result));
        }

        private static void ReleaseCom(IntPtr comPtr)
        {
            if (comPtr != IntPtr.Zero)
                ((delegate* unmanaged[Stdcall]<IntPtr, uint>)GetVtbl(comPtr, 2))(comPtr);
        }

        private static void CloseAndReleaseCom(IntPtr comPtr)
        {
            if (comPtr == IntPtr.Zero) return;
            if (QueryInterfaceCom(comPtr, IidClosable, out var closable) >= 0 && closable != IntPtr.Zero)
            {
                try { ((delegate* unmanaged[Stdcall]<IntPtr, int>)GetVtbl(closable, 6))(closable); }
                finally { ReleaseCom(closable); }
            }
            ReleaseCom(comPtr);
        }

        private static string HStringToManaged(IntPtr hstr)
        {
            if (hstr == IntPtr.Zero) return "";
            var ptr = WindowsGetStringRawBuffer(hstr, out var len);
            return ptr == IntPtr.Zero || len == 0 ? "" : Marshal.PtrToStringUni(ptr, (int)len) ?? "";
        }

        [DllImport("combase.dll")] private static extern int RoInitialize(int initType);
        [DllImport("combase.dll")] private static extern void RoUninitialize();
        [DllImport("combase.dll", CharSet = CharSet.Unicode)] private static extern int WindowsCreateString(string sourceString, uint length, out IntPtr hstring);
        [DllImport("combase.dll")] private static extern int WindowsDeleteString(IntPtr hstring);
        [DllImport("combase.dll")] private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);
        [DllImport("combase.dll")] private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);
    }
}

