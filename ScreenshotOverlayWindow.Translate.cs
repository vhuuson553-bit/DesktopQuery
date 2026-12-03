using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DesktopSearch;

internal sealed partial class ScreenshotOverlayWindow
{
    private void ToggleInPlaceTranslation()
    {
        if (!selectionLocked || !HasValidSelection)
            return;

        if (inPlaceTranslating)
        {
            CancelInPlaceTranslation();
            return;
        }

        if (translatedOverlays.Count > 0)
        {
            showTranslatedOverlay = !showTranslatedOverlay;
            SyncTranslateUi();
            PositionToolbars(animate: false);
            annotationLayer.InvalidateVisual();
            return;
        }

        _ = RunInPlaceTranslationAsync();
    }

    private void ClearInPlaceTranslation()
    {
        if (translatedOverlays.Count == 0 && !inPlaceTranslating && !showTranslatedOverlay)
            return;
        CancelInPlaceTranslation();
        translatedOverlays.Clear();
        showTranslatedOverlay = false;
        lastInPlaceProvider = "";
        lastInPlaceElapsedMs = 0;
        if (translateSubBar is not null)
            translateSubBar.Visibility = Visibility.Collapsed;
        SyncTranslateUi();
    }

    private void CancelInPlaceTranslation()
    {
        inPlaceTranslateCts?.Cancel();
        inPlaceTranslateCts?.Dispose();
        inPlaceTranslateCts = null;
        inPlaceTranslating = false;
        if (translateBusyPill is not null)
            translateBusyPill.Visibility = Visibility.Collapsed;
    }

    private async Task RunInPlaceTranslationAsync()
    {
        if (!selectionLocked || !HasValidSelection || ActualWidth <= 0 || ActualHeight <= 0)
            return;

        CancelInPlaceTranslation();
        inPlaceTranslating = true;
        inPlaceTranslateCts = new CancellationTokenSource();
        var ct = inPlaceTranslateCts.Token;

        var capturedDipRect = currentDipRect;
        var scaleX = screen.PixelWidth / ActualWidth;
        var scaleY = screen.PixelHeight / ActualHeight;
        var rawBmp = RenderSelectionRawBitmap();
        if (rawBmp is null)
        {
            inPlaceTranslating = false;
            return;
        }

        ShowTranslateBusyPill("正在极速识别并原地翻译…");
        SyncTranslateUi();

        try
        {
            var ocrMode = getOcrMode?.Invoke() ?? OcrEngineMode.Auto;
            var layout = await ScreenshotOcr.RecognizeLayoutAsync(rawBmp, ocrMode, ct);
            if (ct.IsCancellationRequested)
                return;

            if (!layout.Success || layout.Paragraphs.Length == 0)
            {
                ShowTranslateBusyPill(layout.Success ? "选区内未识别到可翻译文字" : (layout.ErrorMessage ?? "识别失败"), autoHideMs: 1800);
                return;
            }

            // 智能跳过已是目标语种的独立文本块（例如中英混排翻中文时，纯中文标签保留原图锐利像素不重绘）
            var joinedAll = string.Join("\n", layout.Paragraphs.Select(p => p.Text));
            var effTarget = OcrTranslator.ResolveEffectiveTarget(joinedAll, inPlaceTargetLang);
            var toTranslateIndices = new List<int>(layout.Paragraphs.Length);
            for (var i = 0; i < layout.Paragraphs.Length; i++)
            {
                if (!IsAlreadyInTargetLanguage(layout.Paragraphs[i].Text, effTarget))
                    toTranslateIndices.Add(i);
            }
            if (toTranslateIndices.Count == 0)
            {
                for (var i = 0; i < layout.Paragraphs.Length; i++)
                    toTranslateIndices.Add(i);
            }

            var sources = toTranslateIndices.Select(i => layout.Paragraphs[i].Text).ToArray();
            var paraDipRects = new Rect[layout.Paragraphs.Length];
            for (var i = 0; i < layout.Paragraphs.Length; i++)
            {
                var p = layout.Paragraphs[i];
                paraDipRects[i] = new Rect(
                    capturedDipRect.Left + p.PixelBounds.Left / scaleX,
                    capturedDipRect.Top + p.PixelBounds.Top / scaleY,
                    p.PixelBounds.Width / scaleX,
                    p.PixelBounds.Height / scaleY);
            }

            // 渐进式上屏：并发翻译每完成一段立即替换该段，无需苦等全部完成
            var liveSlots = new TranslatedBlockOverlay?[sources.Length];
            var doneCount = 0;
            TranslatedBlockOverlay MakeOverlay(int origIdx, string translatedText)
            {
                var p = layout.Paragraphs[origIdx];
                return new TranslatedBlockOverlay(
                    paraDipRects[origIdx],
                    p.Text,
                    translatedText,
                    p.BgColor,
                    p.FgColor,
                    p.AvgLineHeightPx / scaleY,
                    p.LineCount,
                    p.IsCentered,
                    p.IsBold,
                    (p.AvailableWidthPx > 0 ? p.AvailableWidthPx : p.PixelBounds.Width) / scaleX,
                    p.RowGroupIndex);
            }

            void OnParagraphReady(int subIdx, string translatedText)
            {
                if (ct.IsCancellationRequested || subIdx < 0 || subIdx >= toTranslateIndices.Count)
                    return;
                var overlayItem = MakeOverlay(toTranslateIndices[subIdx], translatedText);
                Dispatcher.BeginInvoke(() =>
                {
                    if (ct.IsCancellationRequested)
                        return;
                    liveSlots[subIdx] = overlayItem;
                    doneCount++;
                    translatedOverlays.Clear();
                    foreach (var slot in liveSlots)
                    {
                        if (slot is not null)
                            translatedOverlays.Add(slot);
                    }
                    showTranslatedOverlay = true;
                    if (doneCount < sources.Length)
                        translateBusyText.Text = $"已翻译 {doneCount}/{sources.Length} 块…";
                    annotationLayer.InvalidateVisual();
                });
            }

            var (ok, translatedParts, providerLabel, elapsedMs, err) = await OcrTranslator.TranslateParagraphsAsync(
                sources,
                effTarget,
                TranslateChannelMode.Auto,
                getDeepSeekConfig?.Invoke(),
                ct,
                onParagraphTranslated: OnParagraphReady);
            if (ct.IsCancellationRequested)
                return;

            if (!ok || translatedParts.Length != sources.Length)
            {
                ShowTranslateBusyPill(err ?? "翻译失败，请检查网络连接", autoHideMs: 2200);
                return;
            }

            translatedOverlays.Clear();
            for (var i = 0; i < sources.Length; i++)
                translatedOverlays.Add(MakeOverlay(toTranslateIndices[i], translatedParts[i]));

            showTranslatedOverlay = true;
            translateBusyPill.Visibility = Visibility.Collapsed;
            var totalMs = layout.ElapsedMs + elapsedMs;
            lastInPlaceProvider = providerLabel;
            lastInPlaceElapsedMs = elapsedMs;
            translateStatusText.Text = $"已原地替换 ({totalMs / 1000.0:F2}s · {providerLabel})";
            if (currentTool != ScreenshotTool.Select)
            {
                currentTool = ScreenshotTool.Select;
                SyncToolButtonStyles();
            }
            SyncTranslateUi();
            PositionToolbars(animate: false);
            annotationLayer.InvalidateVisual();
        }
        finally
        {
            inPlaceTranslating = false;
            SyncTranslateUi();
        }
    }

    private static bool IsAlreadyInTargetLanguage(string text, TranslateTargetLanguage target)
    {
        if (string.IsNullOrWhiteSpace(text))
            return true;
        int cjk = 0, letters = 0;
        foreach (var ch in text)
        {
            if (ch >= 0x4E00 && ch <= 0x9FFF) cjk++;
            else if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z')) letters++;
        }
        return target switch
        {
            TranslateTargetLanguage.SimplifiedChinese => cjk >= 2 && letters <= Math.Max(2, cjk / 2),
            TranslateTargetLanguage.English => letters >= 3 && cjk == 0,
            _ => false
        };
    }

    private void ShowTranslateBusyPill(string text, int autoHideMs = 0)
    {
        translateBusyText.Text = text;
        translateBusyPill.Visibility = Visibility.Visible;
        translateBusyPill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var pw = translateBusyPill.DesiredSize.Width;
        var ph = translateBusyPill.DesiredSize.Height;
        var cx = currentDipRect.Left + (currentDipRect.Width - pw) * 0.5;
        var cy = currentDipRect.Top + (currentDipRect.Height - ph) * 0.5;
        Canvas.SetLeft(translateBusyPill, Math.Round(Math.Clamp(cx, 12, Math.Max(12, ActualWidth - pw - 12))));
        Canvas.SetTop(translateBusyPill, Math.Round(Math.Clamp(cy, 12, Math.Max(12, ActualHeight - ph - 12))));

        if (autoHideMs > 0)
        {
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(autoHideMs) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (!inPlaceTranslating)
                    translateBusyPill.Visibility = Visibility.Collapsed;
            };
            timer.Start();
        }
    }

    private void SyncTranslateUi()
    {
        var active = showTranslatedOverlay || inPlaceTranslating;
        translateButton.Background = active ? new SolidColorBrush(WeChatGreenSoft) : Brushes.Transparent;
        SetWhiteBarButtonStroke(translateButton, active ? WeChatGreen : WhiteBarIconStroke);
        if (translateToggleBtn is not null)
        {
            translateToggleBtn.Content = showTranslatedOverlay ? "对照原图" : "显示译文";
            translateToggleBtn.Background = showTranslatedOverlay ? new SolidColorBrush(WeChatGreenSoft) : Brushes.Transparent;
            translateToggleBtn.Foreground = new SolidColorBrush(showTranslatedOverlay ? WeChatGreen : WhiteBarIconStroke);
        }
        if (translateLangBtn is not null)
            translateLangBtn.Content = $"{OcrTranslator.GetTargetDisplayName(inPlaceTargetLang)} ▾";
    }

    private void OpenInPlaceLanguageMenu()
    {
        var menu = new ContextMenu();
        (string Label, TranslateTargetLanguage Lang)[] options =
        [
            ("自动中英互译", TranslateTargetLanguage.Auto),
            ("翻译为 简体中文", TranslateTargetLanguage.SimplifiedChinese),
            ("翻译为 English", TranslateTargetLanguage.English),
            ("翻译为 日本語", TranslateTargetLanguage.Japanese),
            ("翻译为 한국어", TranslateTargetLanguage.Korean)
        ];
        foreach (var (label, lang) in options)
        {
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = inPlaceTargetLang == lang };
            item.Click += (_, _) =>
            {
                inPlaceTargetLang = lang;
                SyncTranslateUi();
                _ = RunInPlaceTranslationAsync();
            };
            menu.Items.Add(item);
        }
        menu.PlacementTarget = translateLangBtn;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private static string JoinOverlaysPreservingRows(IReadOnlyList<TranslatedBlockOverlay> overlays, bool translated)
    {
        if (overlays.Count == 0)
            return "";
        var sb = new System.Text.StringBuilder();
        TranslatedBlockOverlay? prev = null;
        foreach (var cur in overlays)
        {
            var text = translated ? cur.TranslatedText : cur.OriginalText;
            if (prev is not null)
            {
                if (cur.RowGroupIndex == prev.RowGroupIndex)
                {
                    sb.Append("  ");
                }
                else
                {
                    var vGap = cur.DipBounds.Top - prev.DipBounds.Bottom;
                    var avgH = Math.Max(10, (cur.AvgLineHeightDip + prev.AvgLineHeightDip) * 0.5);
                    sb.AppendLine();
                    if (vGap > avgH * 1.15 || prev.LineCount > 1 || cur.LineCount > 1)
                        sb.AppendLine();
                }
            }
            sb.Append(text);
            prev = cur;
        }
        return sb.ToString().Trim();
    }

    private void CopyInPlaceTranslatedText()
    {
        if (translatedOverlays.Count == 0)
            return;
        var text = JoinOverlaysPreservingRows(translatedOverlays, translated: true);
        try
        {
            Clipboard.SetText(text);
            translateStatusText.Text = "已复制译文 ✓";
        }
        catch (ExternalException) { }
    }

    private static void RenderTranslatedOverlays(
        DrawingContext dc,
        IReadOnlyList<TranslatedBlockOverlay> overlays,
        Point originDip,
        double scaleX,
        double scaleY)
    {
        var scale = (scaleX + scaleY) * 0.5;
        var family = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");
        var normalTypeface = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var boldTypeface = new Typeface(family, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

        // 1. 层级聚类归一化行高（同一正文层级统一字号，真正大号标题保留独立层级）
        var normalizedHeights = new double[overlays.Count];
        var sortedIdx = Enumerable.Range(0, overlays.Count)
            .OrderBy(i => overlays[i].AvgLineHeightDip)
            .ToArray();
        var clusterStart = 0;
        while (clusterStart < sortedIdx.Length)
        {
            var baseH = Math.Max(8.0, overlays[sortedIdx[clusterStart]].AvgLineHeightDip);
            var clusterEnd = clusterStart + 1;
            while (clusterEnd < sortedIdx.Length &&
                   overlays[sortedIdx[clusterEnd]].AvgLineHeightDip <= baseH * 1.45)
            {
                clusterEnd++;
            }
            var midIdx = sortedIdx[(clusterStart + clusterEnd - 1) / 2];
            var tierH = overlays[midIdx].AvgLineHeightDip;
            for (var k = clusterStart; k < clusterEnd; k++)
                normalizedHeights[sortedIdx[k]] = tierH;
            clusterStart = clusterEnd;
        }

        // 2. 为每个区块计算下方硬边界（紧邻下方同列区块的 Top - 3px），从数学上彻底杜绝两段文字重叠撞车
        var hardBottomDip = new double[overlays.Count];
        for (var i = 0; i < overlays.Count; i++)
        {
            var a = overlays[i].DipBounds;
            var aAvailW = Math.Max(a.Width, overlays[i].AvailableWidthDip);
            var aAvailLeft = overlays[i].IsCentered
                ? a.Left + a.Width * 0.5 - aAvailW * 0.5
                : a.Left;
            var aAvailRight = overlays[i].IsCentered
                ? a.Left + a.Width * 0.5 + aAvailW * 0.5
                : a.Left + aAvailW;
            var limit = double.PositiveInfinity;
            for (var j = 0; j < overlays.Count; j++)
            {
                if (i == j) continue;
                var b = overlays[j].DipBounds;
                if (b.Top < a.Bottom - 2) continue; // 不在下方
                var bAvailW = Math.Max(b.Width, overlays[j].AvailableWidthDip);
                var bAvailLeft = overlays[j].IsCentered
                    ? b.Left + b.Width * 0.5 - bAvailW * 0.5
                    : b.Left;
                var bAvailRight = overlays[j].IsCentered
                    ? b.Left + b.Width * 0.5 + bAvailW * 0.5
                    : b.Left + bAvailW;
                var horizOverlap = Math.Min(aAvailRight, bAvailRight) > Math.Max(aAvailLeft, bAvailLeft) + 4;
                if (horizOverlap && b.Top < limit)
                    limit = b.Top - 3.0;
            }
            hardBottomDip[i] = limit;
        }

        var prepared = new List<(Rect CoverRect, Rect ClipRect, Color BgColor, FormattedText Formatted, Point DrawPos)>(overlays.Count);

        for (var idx = 0; idx < overlays.Count; idx++)
        {
            var block = overlays[idx];
            var normLineH = normalizedHeights[idx];
            var x = (block.DipBounds.Left - originDip.X) * scaleX;
            var y = (block.DipBounds.Top - originDip.Y) * scaleY;
            var w = Math.Max(12 * scaleX, block.DipBounds.Width * scaleX);
            var h = Math.Max(12 * scaleY, block.DipBounds.Height * scaleY);
            var padX = 3.0 * scaleX;
            var padY = 2.0 * scaleY;

            var fgBrush = new SolidColorBrush(block.FgColor);
            fgBrush.Freeze();
            var tf = block.IsBold ? boldTypeface : normalTypeface;

            var availW = Math.Max(24 * scale, Math.Max(w, block.AvailableWidthDip * scale));
            var baseFs = Math.Clamp(normLineH * 0.68 * scale, 10.5 * scale, 44.0 * scale);
            var minFs = Math.Max(8.5 * scale, baseFs * 0.64);

            // 允许使用的最大垂直高度：严格不超过下方邻块的上边缘
            var maxAllowedH = double.IsPositiveInfinity(hardBottomDip[idx])
                ? Math.Max(h + padY * 2, h * 1.45)
                : Math.Max(h, (hardBottomDip[idx] - block.DipBounds.Top) * scaleY);

            FormattedText BuildWrapped(double fs, double maxW, TextAlignment align) => new(
                block.TranslatedText,
                System.Globalization.CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                tf,
                fs,
                fgBrush,
                1.0)
            {
                MaxTextWidth = maxW,
                LineHeight = fs * 1.24,
                TextAlignment = align
            };

            FormattedText formatted;
            double drawX;
            double drawY;
            Rect coverRect;
            var alignMode = block.IsCentered ? TextAlignment.Center : TextAlignment.Left;
            var centerX = x + w * 0.5;

            // 短单行标题/表格单元格：仅当微调字号(>=0.78×)就能单行放下时才单行；长句子一律正常换行，绝不缩成 8px 蚂蚁字！
            var trySingleLine = block.LineCount <= 1 && block.TranslatedText.Length <= 48;
            if (trySingleLine)
            {
                FormattedText BuildSingle(double fs) => new(
                    block.TranslatedText,
                    System.Globalization.CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    tf,
                    fs,
                    fgBrush,
                    1.0);

                var singleFt = BuildSingle(baseFs);
                if (singleFt.Width <= availW + 2 * scale)
                {
                    formatted = singleFt;
                    drawX = block.IsCentered ? centerX - formatted.Width * 0.5 : x;
                    drawY = y + (h - formatted.Height) * 0.5;
                    var cl = Math.Min(x, drawX) - padX;
                    var cr = Math.Max(x + w, drawX + formatted.Width) + padX;
                    var ct = Math.Min(y, drawY) - padY;
                    var cb = Math.Max(y + h, drawY + formatted.Height) + padY;
                    coverRect = new Rect(cl, ct, Math.Max(8, cr - cl), Math.Max(8, cb - ct));
                    prepared.Add((coverRect, coverRect, block.BgColor, formatted, new Point(drawX, drawY)));
                    continue;
                }

                var gentleMinFs = Math.Max(minFs, baseFs * 0.78);
                var fitFs = baseFs * (availW / Math.Max(1, singleFt.Width)) * 0.98;
                if (fitFs >= gentleMinFs)
                {
                    formatted = BuildSingle(fitFs);
                    drawX = block.IsCentered ? centerX - formatted.Width * 0.5 : x;
                    drawY = y + (h - formatted.Height) * 0.5;
                    var cl = Math.Min(x, drawX) - padX;
                    var cr = Math.Max(x + w, drawX + formatted.Width) + padX;
                    var ct = Math.Min(y, drawY) - padY;
                    var cb = Math.Max(y + h, drawY + formatted.Height) + padY;
                    coverRect = new Rect(cl, ct, Math.Max(8, cr - cl), Math.Max(8, cb - ct));
                    prepared.Add((coverRect, coverRect, block.BgColor, formatted, new Point(drawX, drawY)));
                    continue;
                }
            }

            // 通用多行自适应排版（二分搜索在 [minFs, baseFs] 中求最大不溢出字号）
            var wrapW = Math.Max(24 * scale, availW);
            formatted = BuildWrapped(baseFs, wrapW, alignMode);
            if (formatted.Height > maxAllowedH)
            {
                double lo = 8.0 * scale, hi = baseFs;
                var best = BuildWrapped(lo, wrapW, alignMode);
                for (var iter = 0; iter < 8; iter++)
                {
                    var mid = (lo + hi) * 0.5;
                    var cand = BuildWrapped(mid, wrapW, alignMode);
                    if (cand.Height <= maxAllowedH)
                    {
                        best = cand;
                        lo = mid;
                    }
                    else
                    {
                        hi = mid;
                    }
                }
                formatted = best;
            }

            drawX = block.IsCentered ? centerX - wrapW * 0.5 : x;
            drawY = formatted.Height < h ? y + (h - formatted.Height) * 0.5 : y;
            var actualW = Math.Min(wrapW, formatted.Width);
            var coverL = (block.IsCentered ? Math.Min(x, centerX - actualW * 0.5) : Math.Min(x, drawX)) - padX;
            var coverR = (block.IsCentered ? Math.Max(x + w, centerX + actualW * 0.5) : Math.Max(x + w, drawX + actualW)) + padX;
            var coverH = Math.Min(maxAllowedH + padY, Math.Max(h + padY * 2, formatted.Height + padY * 2));
            coverRect = new Rect(coverL, y - padY, Math.Max(8, coverR - coverL), Math.Max(h + padY * 2, coverH));
            var clipRect = new Rect(coverL, y - padY, Math.Max(8, coverR - coverL), Math.Max(h + padY, maxAllowedH + padY));
            prepared.Add((coverRect, clipRect, block.BgColor, formatted, new Point(drawX, drawY)));
        }

        // 两遍绘制 + 逐块严格裁剪：先擦除所有原背景，再在各自裁剪框内绘制译文，绝不互撞重叠
        foreach (var item in prepared)
        {
            var bgBrush = new SolidColorBrush(item.BgColor);
            bgBrush.Freeze();
            dc.DrawRoundedRectangle(bgBrush, null, item.CoverRect, 3 * scale, 3 * scale);
        }
        foreach (var item in prepared)
        {
            dc.PushClip(new RectangleGeometry(item.ClipRect));
            dc.DrawText(item.Formatted, item.DrawPos);
            dc.Pop();
        }
    }

}
