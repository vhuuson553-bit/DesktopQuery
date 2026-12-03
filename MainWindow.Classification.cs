using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace DesktopSearch;

public partial class MainWindow
{
    private string? classificationAnalysisStatus;

    private IReadOnlyList<DesktopClassificationRule> ClassificationRules =>
        data.Current.DesktopClassificationRules ?? DesktopClassification.DefaultRules;

    private DeepSeekConfig CurrentDeepSeekConfig => new(
        data.Current.DeepSeekApiKey ?? "",
        data.Current.DeepSeekBaseUrl ?? DeepSeekConfig.DefaultBaseUrl,
        data.Current.DeepSeekModel ?? "",
        data.Current.DeepSeekReasoningEffort,
        data.Current.AllowAgentCreateFolder,
        data.Current.AgentFolderPriority);

    private static string PersonalDesktopPath()
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        return string.IsNullOrWhiteSpace(desktop) ? "" : Path.TrimEndingDirectorySeparator(Path.GetFullPath(desktop));
    }

    private string EffectiveClassificationTargetRoot(string desktop)
    {
        var configured = data.Current.ClassificationTargetRoot;
        if (string.IsNullOrWhiteSpace(configured))
            return desktop;
        try
        {
            return DesktopClassification.NormalizeRoot(configured);
        }
        catch
        {
            return desktop;
        }
    }

    private void RenderClassificationSettings()
    {
        var ds = CurrentDeepSeekConfig;
        var count = ClassificationRules.Count;
        var targetLabel = string.IsNullOrWhiteSpace(data.Current.ClassificationTargetRoot)
            ? ""
            : $"目标：{data.Current.ClassificationTargetRoot} · ";
        ClassificationRuleSummary.Text = ds.IsConfigured
            ? $"{targetLabel}已启用 DeepSeek 智能归类（{ds.EffectiveModel}）· 另含 {count} 条本地规则"
            : count == 0
                ? $"{targetLabel}未配置 DeepSeek Key，点击「配置」填入 API Key 即可开启智能归类。"
                : $"{targetLabel}未配置 DeepSeek Key · 当前使用 {count} 条本地关键词规则";
    }

    private void EditClassificationRulesClick(object sender, RoutedEventArgs e)
    {
        var desktop = PersonalDesktopPath();
        if (desktop.Length == 0)
        {
            Notify("未找到当前用户的桌面文件夹。");
            return;
        }

        var dialog = new ClassificationRulesDialog(desktop, ClassificationRules, CurrentDeepSeekConfig, index.CanManage,
            data.Current.ArchiveLearningEnabled, data.Current.ArchiveMemory ?? [], HistoryRetentionDays,
            data.Current.ClassificationTargetRoot,
            (rules, ds, archiveLearning, retentionDays, targetRoot) => UpdateState(current => current with
            {
                DesktopClassificationRules = rules,
                ArchiveLearningEnabled = archiveLearning,
                ClassificationTargetRoot = string.IsNullOrWhiteSpace(targetRoot) ? null : DesktopClassification.NormalizeRoot(targetRoot),
                DeepSeekReasoningEffort = ds.EffectiveReasoningEffort,
                AllowAgentCreateFolder = ds.AllowCreateFolder,
                AgentFolderPriority = ds.AllowCreateFolder ? ds.EffectiveFolderPriority : current.AgentFolderPriority,
                ClassificationHistoryRetentionDays = ClassificationHistoryStore.NormalizeRetentionDays(retentionDays),
                DeepSeekApiKey = string.IsNullOrWhiteSpace(ds.ApiKey) ? null : ds.ApiKey.Trim(),
                DeepSeekBaseUrl = string.IsNullOrWhiteSpace(ds.BaseUrl) || ds.BaseUrl.Equals(DeepSeekConfig.DefaultBaseUrl, StringComparison.OrdinalIgnoreCase)
                    ? null : ds.BaseUrl.Trim(),
                DeepSeekModel = string.IsNullOrWhiteSpace(ds.Model) ? null : ds.Model.Trim()
            })) { Owner = this };
        if (dialog.ShowDialog() != true)
            return;
        ClassificationHistory.PruneExpired(HistoryRetentionDays);
        RenderClassificationSettings();
        Notify(CurrentDeepSeekConfig.IsConfigured ? "已保存归类与 DeepSeek 配置。" : "已保存归类配置。");
    }

    private ClassificationHistoryStore? classificationHistory;

    private int HistoryRetentionDays =>
        ClassificationHistoryStore.NormalizeRetentionDays(data.Current.ClassificationHistoryRetentionDays);

    private ClassificationHistoryStore ClassificationHistory =>
        classificationHistory ??= new ClassificationHistoryStore(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DesktopSearch", "classification-history.json"));

    private void DesktopClassifyContextOpening(object sender, ContextMenuEventArgs e)
    {
        var menu = DesktopClassifyButton.ContextMenu;
        menu.Items.Clear();
        menu.Items.Add(MenuAction("查看归类历史", OpenClassificationHistory));
        menu.Items.Add(MenuAction("归类规则与 AI 设置", () => Navigate(Page.Settings)));
    }

    private void OpenClassificationHistory()
    {
        var desktop = PersonalDesktopPath();
        var dialog = new ClassificationHistoryDialog(ClassificationHistory, desktop, HistoryRetentionDays, restoredPairs =>
        {
            if (restoredPairs.Count > 0 && ChangeData(() => data.RelocateBatch(restoredPairs, GetManagedLocation)))
            {
                RenderSpotlightShortcutSettings();
                spotlightWindow?.SyncShortcuts();
            }
            RefreshFileViews();
        }) { Owner = this };
        dialog.ShowDialog();
    }

    private async void DesktopClassifyClick(object sender, RoutedEventArgs e)
    {
        if (fileActionInProgress)
            return;
        var rules = ClassificationRules;
        var deepSeek = CurrentDeepSeekConfig;
        var memory = data.Current.ArchiveLearningEnabled ? data.Current.ArchiveMemory ?? [] : [];
        var useArchiveContext = deepSeek.IsConfigured || memory.Length > 0;
        if (!useArchiveContext && rules.Count == 0)
        {
            Notify("请先在「设置 → 桌面与整理 → 归类」中配置 DeepSeek Key 或归类规则。");
            return;
        }
        var desktop = PersonalDesktopPath();
        if (desktop.Length == 0)
        {
            Notify("未找到当前用户的桌面文件夹。");
            return;
        }
        var targetRoot = EffectiveClassificationTargetRoot(desktop);
        var isCustomRoot = !targetRoot.Equals(DesktopClassification.NormalizeRoot(desktop), StringComparison.OrdinalIgnoreCase);
        if (isCustomRoot && !Directory.Exists(targetRoot))
        {
            Notify($"归类目标位置「{targetRoot}」不存在或暂不可访问，请在「设置 → 归类」中重新选择。");
            return;
        }
        Func<string, bool> canManageTarget = isCustomRoot
            ? path => DesktopClassification.CanManageUnderRoot(targetRoot, path)
            : index.CanManage;

        fileActionInProgress = true;
        RenderFileActions();
        ResetClassificationReasoning();
        try
        {
            if (useArchiveContext)
                SetClassificationStatus("正在匹配归类目标…");
            var candidates = await Task.Run(() =>
            {
                if (!useArchiveContext)
                    return DesktopClassification.Preview(desktop, rules, canManageTarget, allowCreateFolder: deepSeek.AllowCreateFolder, targetRoot: targetRoot);
                var archive = isCustomRoot
                    ? BuildCustomArchiveContext(targetRoot, memory, canManageTarget)
                    : index.GetArchiveContext(desktop, memory);
                return DesktopClassification.Preview(desktop, rules, canManageTarget, archive, allowCreateFolder: deepSeek.AllowCreateFolder, targetRoot: targetRoot);
            });

            if (candidates.Length == 0)
            {
                Notify("桌面没有可归类的文档、图片或压缩包。");
                return;
            }

            if (deepSeek.IsConfigured)
                candidates = await AnalyzeClassificationAsync(deepSeek, candidates, targetRoot);

            SetClassificationStatus(null);
            ClassificationReasoningPopup.IsOpen = false;
            var dialog = new DesktopClassificationDialog(candidates, targetRoot) { Owner = this };
            if (dialog.ShowDialog() != true)
                return;

            var requests = dialog.Requests;
            var result = await Task.Run(() => DesktopClassification.Move(desktop, requests, index.CanManage, targetRoot, canManageTarget));
            var recorded = true;
            if (result.Moved.Count > 0)
            {
                ClassificationHistory.Append(result.Moved, result.CreatedFolders, HistoryRetentionDays);
                RefreshFileViews();
                recorded = ChangeData(() => data.RecordClassification(targetRoot, result.Moved, GetManagedLocation));
            }
            var recordNotice = recorded ? "" : "本地归档记录未保存。";
            if (result.Skipped.Count > 0)
            {
                var details = string.Join("\n", result.Skipped.Take(6));
                if (result.Skipped.Count > 6)
                    details += $"\n…另有 {result.Skipped.Count - 6} 项未移动";
                FolderNameDialog.ShowNotice(this, "归类结果",
                    $"已移动 {result.Moved.Count} 项，{result.Skipped.Count} 项未移动。{recordNotice}\n\n{details}");
            }
            else
                Notify($"已归类 {result.Moved.Count} 项。{recordNotice}");
        }
        catch (DirectoryNotFoundException)
        {
            Notify(isCustomRoot
                ? $"目标位置「{targetRoot}」下还没有可用的子文件夹，请新建子文件夹或开启「允许 Agent 自动新建文件夹」。"
                : "桌面上还没有可用的目标文件夹，请先新建文件夹或在「设置 → 归类」中检查配置。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Notify("无法读取桌面文件，请检查访问权限后重试。");
        }
        finally
        {
            if (classificationAnalysisStatus is not null)
                SetClassificationStatus(null);
            fileActionInProgress = false;
            RenderFileActions();
        }
    }

    private async Task<DesktopClassification.Candidate[]> AnalyzeClassificationAsync(
        DeepSeekConfig deepSeek, DesktopClassification.Candidate[] candidates, string desktop)
    {
        var requests = candidates.Where(candidate => !candidate.KeepLocalSuggestion)
            .Select(candidate => candidate.ModelContext).OfType<ArchiveFileContext>()
            .Where(file => deepSeek.AllowCreateFolder || file.Folders.Length > 0).ToArray();
        if (requests.Length == 0)
            return candidates;

        SetClassificationStatus($"正在使用 DeepSeek 智能分析 {requests.Length} 个桌面文件…");
        try
        {
            var (suggestions, error) = await StreamClassificationAsync(deepSeek, requests);
            if (error is not null)
                Notify(suggestions.Count == 0 ? $"DeepSeek 分析失败，已切换本地预览：{error}"
                    : $"部分文件已切换本地建议：{error}");
            return DesktopClassification.ApplyAiSuggestions(candidates, suggestions, desktop);
        }
        finally
        {
            SetClassificationStatus(null);
        }
    }

    private DesktopArchiveContext BuildCustomArchiveContext(string targetRoot, IReadOnlyList<ArchiveMemoryEntry> memory,
        Func<string, bool> canManageTarget)
    {
        var folders = DesktopClassification.CollectTargetFolders(targetRoot, [], canManageTarget);
        var examples = diskIndex is not null
            ? diskIndex.ReadArchiveExamples(targetRoot, folders)
            : new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        if (examples.Count == 0 && folders.Length > 0)
        {
            foreach (var folder in folders.Take(80))
            {
                try
                {
                    var names = new DirectoryInfo(Path.Combine(targetRoot, folder)).EnumerateFiles()
                        .Where(f => DesktopIndex.CanIndexFile(f.Name, f.Attributes) &&
                            DesktopFileTypes.Identify(f.Name) is { Kind: EntryKind.Document })
                        .Take(16).Select(f => f.Name).ToArray();
                    if (names.Length > 0)
                        examples[folder] = names;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        return new DesktopArchiveContext(folders, examples, memory);
    }

    private void SetClassificationStatus(string? message)
    {
        classificationAnalysisStatus = message;
        RenderStatus();
    }
}
