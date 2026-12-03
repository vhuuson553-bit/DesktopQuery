using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace DesktopSearch;

internal partial class ClassificationRulesDialog : Window
{
    private readonly string desktop;
    private readonly Func<string, bool> canManage;
    private readonly Func<DesktopClassificationRule[], DeepSeekConfig, bool, int, string?, bool> save;
    private readonly ObservableCollection<RuleDraft> drafts;
    private string? customTargetRoot;
    private int historyRetentionDays = 3;
    private bool keyVisible;
    private bool syncingKey;
    private const int DefaultThinkingIndex = 2;
    private static readonly (string? Value, string Label, string Description)[] ThinkingLevels =
    [
        ("none", "关闭", "直接生成归类建议。"),
        ("low", "轻度", "适合路径明确的常规归类。"),
        (null, "模型默认", "跟随所选模型和接口的默认设置。"),
        ("high", "深度", "让模型多比较几个可能的去向。"),
        ("max", "最强", "适合较难判断的文件，通常等待更久。")
    ];

    public ClassificationRulesDialog(string desktop, IReadOnlyList<DesktopClassificationRule> rules,
        DeepSeekConfig deepSeek, Func<string, bool> canManage,
        bool archiveLearning, IReadOnlyList<ArchiveMemoryEntry> memory,
        int historyRetentionDays,
        string? targetRoot,
        Func<DesktopClassificationRule[], DeepSeekConfig, bool, int, string?, bool> save)
    {
        this.desktop = desktop;
        this.canManage = canManage;
        this.save = save;
        this.historyRetentionDays = ClassificationHistoryStore.NormalizeRetentionDays(historyRetentionDays);
        customTargetRoot = NormalizeCustomTargetRoot(targetRoot);
        drafts = new(rules.Where(rule => rule is not null).Select(rule => new RuleDraft
        {
            Folder = DesktopClassification.IsDesktopSubfolder(rule.Folder) ? rule.Folder : null,
            Keywords = string.Join("、", rule.Keywords ?? []),
            ImagesOnly = rule.ImagesOnly
        }));
        InitializeComponent();
        RenderTargetRoot();
        RulesList.ItemsSource = drafts;
        RefreshEmptyHint();

        syncingKey = true;
        ApiKeyPasswordBox.Password = deepSeek.ApiKey ?? "";
        ApiKeyTextBox.Text = deepSeek.ApiKey ?? "";
        syncingKey = false;
        UpdateApiKeyHint();

        BaseUrlBox.Text = string.IsNullOrWhiteSpace(deepSeek.BaseUrl) ? DeepSeekConfig.DefaultBaseUrl : deepSeek.BaseUrl;
        ModelTextBox.Text = deepSeek.Model ?? "";
        UpdateModelHint();
        ThinkingSlider.Value = Array.FindIndex(ThinkingLevels, level => level.Value == deepSeek.EffectiveReasoningEffort);
        ThinkingSlider.ValueChanged += (_, _) => UpdateThinkingLabel();
        UpdateThinkingLabel();
        ArchiveLearningToggle.IsChecked = archiveLearning;
        AllowCreateFolderToggle.IsChecked = deepSeek.AllowCreateFolder;
        if (deepSeek.EffectiveFolderPriority == DeepSeekConfig.PriorityCreateFirst)
            PriorityCreateRadio.IsChecked = true;
        else
            PriorityExistingRadio.IsChecked = true;
        UpdateFolderPriorityVisibility();
        RenderRetentionButtons();
        var folderCount = memory.Where(entry => entry is not null && DesktopClassification.IsDesktopSubfolder(entry.Folder))
            .Select(entry => entry.Folder).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        ArchiveMemorySummary.Text = folderCount > 0
            ? $"本机已记录 {memory.Count} 种文件命名模式，涉及 {folderCount} 个归档目录。"
            : "完成归类后，会在本机记住类似文件的去向。";
    }

    private string CurrentApiKey => (keyVisible ? ApiKeyTextBox.Text : ApiKeyPasswordBox.Password).Trim();

    private DeepSeekConfig BuildDeepSeekConfig() => new(
        CurrentApiKey,
        string.IsNullOrWhiteSpace(BaseUrlBox.Text) ? DeepSeekConfig.DefaultBaseUrl : BaseUrlBox.Text.Trim(),
        ModelTextBox.Text?.Trim() ?? "",
        ThinkingLevels[(int)ThinkingSlider.Value].Value,
        AllowCreateFolderToggle.IsChecked == true,
        PriorityCreateRadio.IsChecked == true ? DeepSeekConfig.PriorityCreateFirst : DeepSeekConfig.PriorityExistingFirst);

    private void AllowCreateFolderChanged(object sender, RoutedEventArgs e) => UpdateFolderPriorityVisibility();

    private void UpdateFolderPriorityVisibility()
    {
        if (FolderPriorityPanel is not null)
            FolderPriorityPanel.Visibility = AllowCreateFolderToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RetentionDaysClick(object sender, RoutedEventArgs e)
    {
        historyRetentionDays = ReferenceEquals(sender, Retention7DaysButton) ? 7
            : ReferenceEquals(sender, Retention30DaysButton) ? 30
            : 3;
        RenderRetentionButtons();
    }

    private void RenderRetentionButtons()
    {
        Retention3DaysButton.Tag = historyRetentionDays == 3 ? "Active" : null;
        Retention7DaysButton.Tag = historyRetentionDays == 7 ? "Active" : null;
        Retention30DaysButton.Tag = historyRetentionDays == 30 ? "Active" : null;
    }

    private void ToggleThinkingPopupClick(object sender, RoutedEventArgs e) =>
        ThinkingPopup.IsOpen = !ThinkingPopup.IsOpen;

    private void ResetThinkingClick(object sender, RoutedEventArgs e) => ThinkingSlider.Value = DefaultThinkingIndex;

    private void UpdateThinkingLabel()
    {
        var selected = (int)ThinkingSlider.Value;
        var level = ThinkingLevels[selected];
        ThinkingCurrentText.Text = level.Label;
        ThinkingPopupLabel.Text = level.Label;
        ThinkingDescription.Text = level.Description;
        for (var index = 0; index < ThinkingScaleLabels.Children.Count; index++)
        {
            if (ThinkingScaleLabels.Children[index] is not TextBlock label)
                continue;
            label.FontWeight = index == selected ? FontWeights.SemiBold : FontWeights.Normal;
            label.SetResourceReference(TextBlock.ForegroundProperty, index == selected ? "AccentInk" : "Secondary");
        }
    }

    private void ModelTextChanged(object sender, TextChangedEventArgs e) => UpdateModelHint();

    private void UpdateModelHint() =>
        ModelHint.Visibility = string.IsNullOrWhiteSpace(ModelTextBox.Text) ? Visibility.Visible : Visibility.Collapsed;

    private void ToggleModelDropdownClick(object sender, RoutedEventArgs e) =>
        ModelDropdownPopup.IsOpen = !ModelDropdownPopup.IsOpen;

    private void ModelDropdownOpened(object? sender, EventArgs e)
    {
        ModelChevronRotate.BeginAnimation(RotateTransform.AngleProperty,
            new System.Windows.Media.Animation.DoubleAnimation(180, TimeSpan.FromMilliseconds(160))
            { EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut } });
    }

    private void ModelDropdownClosed(object? sender, EventArgs e)
    {
        ModelChevronRotate.BeginAnimation(RotateTransform.AngleProperty,
            new System.Windows.Media.Animation.DoubleAnimation(0, TimeSpan.FromMilliseconds(160))
            { EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut } });
    }

    private void ModelListSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ModelListBox.SelectedItem is string model)
        {
            ModelTextBox.Text = model;
            ModelTextBox.CaretIndex = model.Length;
            ModelDropdownPopup.IsOpen = false;
            UpdateModelHint();
        }
    }

    private async void FetchModelsClick(object sender, RoutedEventArgs e)
    {
        var config = BuildDeepSeekConfig();
        if (!config.IsConfigured)
        {
            TestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xD6, 0x45, 0x45));
            TestStatusText.Text = "请先输入 API Key 再拉取模型。";
            return;
        }

        FetchModelsButton.IsEnabled = false;
        TestConnectionButton.IsEnabled = false;
        TestStatusText.SetResourceReference(TextBlock.ForegroundProperty, "Secondary");
        TestStatusText.Text = "正在从上游拉取可用模型…";
        try
        {
            var (ok, models, message) = await DeepSeekClassifier.FetchModelsAsync(config);
            TestStatusText.Foreground = ok
                ? (Brush)FindResource("RunningGreen")
                : new SolidColorBrush(Color.FromRgb(0xD6, 0x45, 0x45));
            TestStatusText.Text = message;
            if (!ok)
                return;

            var current = ModelTextBox.Text?.Trim() ?? "";
            ModelListBox.ItemsSource = models;
            ModelListEmpty.Visibility = models.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (!string.IsNullOrWhiteSpace(current) && models.Contains(current, StringComparer.OrdinalIgnoreCase))
            {
                ModelTextBox.Text = models.First(m => m.Equals(current, StringComparison.OrdinalIgnoreCase));
            }
            else if (string.IsNullOrWhiteSpace(current))
            {
                ModelTextBox.Text = models.FirstOrDefault(m => m.Equals("deepseek-chat", StringComparison.OrdinalIgnoreCase))
                    ?? models[0];
            }
            UpdateModelHint();
            ModelDropdownPopup.IsOpen = true;
        }
        finally
        {
            FetchModelsButton.IsEnabled = true;
            TestConnectionButton.IsEnabled = true;
        }
    }

    private void SwitchTabClick(object sender, RoutedEventArgs e)
    {
        var showLocal = ReferenceEquals(sender, LocalRulesTabButton);
        DeepSeekTabButton.Tag = showLocal ? null : "Active";
        LocalRulesTabButton.Tag = showLocal ? "Active" : null;
        DeepSeekPanel.Visibility = showLocal ? Visibility.Collapsed : Visibility.Visible;
        LocalRulesPanel.Visibility = showLocal ? Visibility.Visible : Visibility.Collapsed;
        AddRuleButton.Visibility = showLocal ? Visibility.Visible : Visibility.Collapsed;
        ErrorText.Text = "";
    }

    private void ApiKeyPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (syncingKey)
            return;
        syncingKey = true;
        ApiKeyTextBox.Text = ApiKeyPasswordBox.Password;
        syncingKey = false;
        UpdateApiKeyHint();
    }

    private void ApiKeyTextChanged(object sender, TextChangedEventArgs e)
    {
        if (syncingKey)
            return;
        syncingKey = true;
        ApiKeyPasswordBox.Password = ApiKeyTextBox.Text;
        syncingKey = false;
        UpdateApiKeyHint();
    }

    private void UpdateApiKeyHint() =>
        ApiKeyHint.Visibility = string.IsNullOrEmpty(CurrentApiKey) ? Visibility.Visible : Visibility.Collapsed;

    private void ToggleKeyClick(object sender, RoutedEventArgs e)
    {
        keyVisible = !keyVisible;
        ToggleKeyButton.Content = keyVisible ? "隐藏" : "显示";
        ApiKeyTextBox.Visibility = keyVisible ? Visibility.Visible : Visibility.Collapsed;
        ApiKeyPasswordBox.Visibility = keyVisible ? Visibility.Collapsed : Visibility.Visible;
        if (keyVisible)
        {
            ApiKeyTextBox.Focus();
            ApiKeyTextBox.CaretIndex = ApiKeyTextBox.Text.Length;
        }
        else
        {
            ApiKeyPasswordBox.Focus();
        }
    }

    private void ClearKeyClick(object sender, RoutedEventArgs e)
    {
        syncingKey = true;
        ApiKeyPasswordBox.Password = "";
        ApiKeyTextBox.Text = "";
        syncingKey = false;
        TestStatusText.Text = "";
        UpdateApiKeyHint();
    }

    private async void TestConnectionClick(object sender, RoutedEventArgs e)
    {
        var config = BuildDeepSeekConfig();
        if (!config.IsConfigured)
        {
            TestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xD6, 0x45, 0x45));
            TestStatusText.Text = "请先输入 DeepSeek API Key。";
            return;
        }

        TestConnectionButton.IsEnabled = false;
        TestStatusText.SetResourceReference(TextBlock.ForegroundProperty, "Secondary");
        TestStatusText.Text = "正在连接 DeepSeek…";
        try
        {
            var (ok, message) = await DeepSeekClassifier.TestConnectionAsync(config);
            TestStatusText.Foreground = ok
                ? (Brush)FindResource("RunningGreen")
                : new SolidColorBrush(Color.FromRgb(0xD6, 0x45, 0x45));
            TestStatusText.Text = message;
        }
        finally
        {
            TestConnectionButton.IsEnabled = true;
        }
    }

    private void AddRuleClick(object sender, RoutedEventArgs e)
    {
        var draft = new RuleDraft();
        drafts.Add(draft);
        RefreshEmptyHint();
        RulesList.ScrollIntoView(draft);
    }

    private void RuleItemGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is ListBoxItem item)
            item.SetCurrentValue(ListBoxItem.IsSelectedProperty, true);
    }

    private void RemoveRuleClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: RuleDraft draft })
            drafts.Remove(draft);
        RefreshEmptyHint();
    }

    private void RefreshEmptyHint()
    {
        EmptyRulesHint.Visibility = drafts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ErrorText.Text = "";
    }

    private string EffectiveTargetRoot => customTargetRoot ?? desktop;

    private string? NormalizeCustomTargetRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            var normalized = DesktopClassification.NormalizeRoot(path);
            return normalized.Equals(DesktopClassification.NormalizeRoot(desktop), StringComparison.OrdinalIgnoreCase)
                ? null : normalized;
        }
        catch { return null; }
    }

    private void RenderTargetRoot()
    {
        if (customTargetRoot is null)
        {
            TargetRootPathText.Text = $"默认：桌面（{desktop}）";
            TargetRootPathText.ToolTip = desktop;
            ResetTargetRootButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            var exists = Directory.Exists(customTargetRoot);
            TargetRootPathText.Text = exists ? customTargetRoot : $"{customTargetRoot}（目录暂不可用）";
            TargetRootPathText.ToolTip = customTargetRoot;
            ResetTargetRootButton.Visibility = Visibility.Visible;
        }
    }

    private void ChooseTargetRootClick(object sender, RoutedEventArgs e)
    {
        var initial = Directory.Exists(EffectiveTargetRoot) ? EffectiveTargetRoot : desktop;
        var dialog = new OpenFolderDialog
        {
            Title = "选择桌面文件归类目标盘符或文件夹",
            InitialDirectory = initial
        };
        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName))
            return;

        if (!Directory.Exists(dialog.FolderName))
        {
            ErrorText.Text = "所选文件夹不存在或无法访问。";
            return;
        }

        customTargetRoot = NormalizeCustomTargetRoot(dialog.FolderName);
        RenderTargetRoot();
        ErrorText.Text = "";
    }

    private void ResetTargetRootClick(object sender, RoutedEventArgs e)
    {
        customTargetRoot = null;
        RenderTargetRoot();
        ErrorText.Text = "";
    }

    private void ChooseFolderClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: RuleDraft draft })
            return;

        var targetRoot = EffectiveTargetRoot;
        var current = draft.Folder is { } folder ? Path.Combine(targetRoot, folder) : targetRoot;
        var dialog = new OpenFolderDialog
        {
            Title = "选择归类目标位置下的子文件夹",
            RootDirectory = targetRoot,
            InitialDirectory = Directory.Exists(current) ? current : targetRoot
        };
        if (dialog.ShowDialog(this) != true)
            return;

        var chosen = DesktopClassification.NormalizeRoot(dialog.FolderName);
        var relative = Path.GetRelativePath(targetRoot, chosen);
        var manageable = customTargetRoot is null
            ? canManage(chosen)
            : DesktopClassification.CanManageUnderRoot(targetRoot, chosen);
        if (!DesktopClassification.IsDesktopSubfolder(relative) || !Directory.Exists(chosen) || !manageable)
        {
            ErrorText.Text = "请选择归类目标位置下可访问的实际子文件夹。";
            return;
        }

        draft.Folder = relative;
        ErrorText.Text = "";
    }

    private void HeaderDragMove(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void CancelClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private void SaveClick(object sender, RoutedEventArgs e)
    {
        var rules = new DesktopClassificationRule[drafts.Count];
        for (var i = 0; i < rules.Length; i++)
        {
            var draft = drafts[i];
            var keywords = draft.Keywords.Split([',', '，', '、', ';', '；', '\r', '\n'],
                    StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (keywords.Length == 0)
            {
                ErrorText.Text = $"请为本地规则第 {i + 1} 条填写关键词。";
                return;
            }
            if (draft.Folder is not { } folder)
            {
                ErrorText.Text = $"请为本地规则第 {i + 1} 条选择目标文件夹。";
                return;
            }

            rules[i] = new(folder, keywords, draft.ImagesOnly);
        }

        if (save(rules, BuildDeepSeekConfig(), ArchiveLearningToggle.IsChecked == true, historyRetentionDays, customTargetRoot))
            DialogResult = true;
        else
            ErrorText.Text = "暂时无法保存配置，请重试。";
    }

    private sealed class RuleDraft : INotifyPropertyChanged
    {
        private string? folder;
        public string Keywords { get; set; } = "";
        public bool ImagesOnly { get; set; }
        public string? Folder
        {
            get => folder;
            set
            {
                if (value == folder)
                    return;
                folder = value;
                PropertyChanged?.Invoke(this, new(nameof(Folder)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
