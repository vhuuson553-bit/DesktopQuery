using System.Collections.Concurrent;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace DesktopSearch;

public partial class MainWindow
{
    private const int MaxReasoningLength = 256_000;
    private readonly StringBuilder classificationReasoning = new();
    private bool classificationReasoningActive;
    private bool hasClassificationReasoningSession;
    private bool classificationReasoningTruncated;
    private int classificationReasoningBatch;
    private string classificationReasoningState = "";
    private string classificationReasoningTail = "";
    private string classificationReasoningEmpty = "";

    private void ResetClassificationReasoning()
    {
        ClassificationReasoningPopup.IsOpen = false;
        ClassificationReasoningText.Clear();
        classificationReasoning.Clear();
        classificationReasoningActive = false;
        hasClassificationReasoningSession = false;
        classificationReasoningTruncated = false;
        classificationReasoningBatch = 0;
        classificationReasoningState = "";
        classificationReasoningTail = "";
        classificationReasoningEmpty = "";
        RenderStatus();
    }

    private async Task<(Dictionary<string, AiClassificationSuggestion> Suggestions, string? Error)>
        StreamClassificationAsync(DeepSeekConfig config, ArchiveFileContext[] files)
    {
        ResetClassificationReasoning();
        classificationReasoningActive = true;
        hasClassificationReasoningSession = true;
        classificationReasoningState = $"DeepSeek 正在分析 {files.Length} 个文件…";
        classificationReasoningEmpty = config.EffectiveReasoningEffort == "none"
            ? "本次设置为关闭思考。" : "等待接口返回思考内容。";
        RenderStatus();

        var updates = new ConcurrentQueue<DeepSeekStreamUpdate>();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(85) };
        timer.Tick += (_, _) => DrainClassificationReasoning(updates);
        timer.Start();
        string? error = null;
        try
        {
            var outcome = await DeepSeekClassifier.ClassifyAsync(config, files, progress: updates.Enqueue);
            error = outcome.Error;
            return outcome;
        }
        finally
        {
            timer.Stop();
            DrainClassificationReasoning(updates);
            classificationReasoningActive = false;
            classificationReasoningState = error is null ? "本次 DeepSeek 分析已结束" : "DeepSeek 分析中断，以下为已收到的内容";
            if (classificationReasoning.Length == 0 &&
                config.EffectiveReasoningEffort != "none")
                classificationReasoningEmpty = "本次接口没有返回可显示的思考内容。";
            RenderStatus();
            if (ClassificationReasoningPopup.IsOpen)
                UpdateClassificationReasoningDetails("");
        }
    }

    private void DrainClassificationReasoning(ConcurrentQueue<DeepSeekStreamUpdate> updates)
    {
        if (updates.IsEmpty)
            return;

        var appended = new StringBuilder();
        while (updates.TryDequeue(out var update))
        {
            var batch = update.BatchCount > 1 ? $" · {update.Batch}/{update.BatchCount} 批" : "";
            switch (update.Stage)
            {
                case DeepSeekStreamStage.BatchStarted:
                    classificationReasoningState = $"DeepSeek 正在分析{batch}…";
                    classificationReasoningTail = "";
                    break;
                case DeepSeekStreamStage.Reasoning when update.Text is { } text:
                    classificationReasoningState = $"DeepSeek 正在思考{batch}…";
                    classificationReasoningTail += text;
                    if (classificationReasoningTail.Length > 200)
                        classificationReasoningTail = classificationReasoningTail[^200..];
                    if (classificationReasoningBatch != update.Batch)
                    {
                        classificationReasoningBatch = update.Batch;
                        if (update.BatchCount > 1)
                        {
                            if (classificationReasoning.Length + appended.Length > 0)
                                appended.AppendLine().AppendLine();
                            appended.AppendLine($"第 {update.Batch} 批（共 {update.BatchCount} 批）");
                        }
                    }
                    appended.Append(text);
                    break;
                case DeepSeekStreamStage.Answer:
                    classificationReasoningState = $"DeepSeek 正在生成归类建议{batch}…";
                    break;
            }
        }
        if (appended.Length > 0)
            classificationReasoning.Append(appended);
        var trimmed = classificationReasoning.Length > MaxReasoningLength;
        if (trimmed)
        {
            classificationReasoning.Remove(0, classificationReasoning.Length - MaxReasoningLength);
            classificationReasoningTruncated = true;
        }

        RenderStatus();
        if (ClassificationReasoningPopup.IsOpen)
            UpdateClassificationReasoningDetails(appended.ToString(), trimmed);
    }

    private void ClassificationReasoningClick(object sender, RoutedEventArgs e)
    {
        if (ClassificationReasoningPopup.IsOpen)
        {
            ClassificationReasoningPopup.IsOpen = false;
            return;
        }
        UpdateClassificationReasoningDetails();
        ClassificationReasoningPopup.IsOpen = true;
    }

    private void ClassificationReasoningOpened(object? sender, EventArgs e) => UpdateClassificationReasoningDetails();

    private void UpdateClassificationReasoningDetails(string? appended = null, bool replace = false)
    {
        ClassificationReasoningState.Text = classificationReasoningTruncated
            ? $"{classificationReasoningState} · 显示最近的内容" : classificationReasoningState;
        var hasText = classificationReasoning.Length > 0;
        var wasEmpty = ClassificationReasoningEmpty.Visibility == Visibility.Visible;
        ClassificationReasoningEmpty.Visibility = Visible(!hasText);
        ClassificationReasoningEmpty.Text = classificationReasoningEmpty;
        ClassificationReasoningText.Visibility = Visible(hasText);
        if (!hasText)
            return;

        var nearEnd = ClassificationReasoningText.VerticalOffset + ClassificationReasoningText.ViewportHeight
            >= ClassificationReasoningText.ExtentHeight - 12;
        if (appended is null || replace || wasEmpty)
            ClassificationReasoningText.Text = classificationReasoning.ToString();
        else if (appended.Length > 0)
            ClassificationReasoningText.AppendText(appended);
        if (appended is null || nearEnd || wasEmpty)
            ClassificationReasoningText.ScrollToEnd();
    }
}
