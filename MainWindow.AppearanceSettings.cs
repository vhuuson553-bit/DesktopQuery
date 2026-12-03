using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DesktopSearch;

public partial class MainWindow
{
    private const string DefaultAccentColor = "#564FE3";
    private static readonly (string Hex, string Name)[] AccentColorPresets =
    [
        (DefaultAccentColor, "默认紫"),
        ("#2563EB", "天空蓝"),
        ("#0EA5E9", "晴空青"),
        ("#0D9488", "青黛"),
        ("#059669", "翡翠绿"),
        ("#D97706", "琥珀橙"),
        ("#E11D48", "珊瑚红"),
        ("#475569", "石墨灰")
    ];

    private static readonly string[] CardColorPresets =
        ["#FAFAFC", "#F1F3F7", "#E7EAF1", "#DDE2EB", "#CDD3DE", "#B9C0CD", "#A5ADBB", "#8F98A8"];

    private double pickerHue;
    private double pickerSaturation;
    private double pickerValue;
    private bool draggingColorPad;
    private bool draggingHueBar;

    private void InitializeAppearanceSettings()
    {
        var swatchStyle = (Style)FindResource("CardColorSwatch");
        foreach (var (hex, name) in AccentColorPresets)
        {
            CardTheme.TryParse(hex, out var color);
            var swatch = new RadioButton
            {
                Style = swatchStyle,
                GroupName = "AccentColorPreset",
                Uid = hex,
                Background = CardTheme.CreateBrush(color),
                Foreground = CardTheme.CreateBrush(CardTheme.Ink(color)),
                Tag = CardTheme.CreateBrush(CardTheme.AccentInk(color)),
                ToolTip = $"{name} {hex}"
            };
            AutomationProperties.SetName(swatch, $"主题色 {name} {hex}");
            swatch.Click += (_, _) => SetAccentColor(color);
            AccentColorPalette.Children.Add(swatch);
        }

        foreach (var hex in CardColorPresets)
        {
            CardTheme.TryParse(hex, out var color);
            var swatch = new RadioButton
            {
                Style = swatchStyle,
                GroupName = "CardColorPreset",
                Uid = hex,
                Background = CardTheme.CreateBrush(color),
                Foreground = CardTheme.CreateBrush(CardTheme.Ink(color)),
                Tag = CardTheme.CreateBrush(CardTheme.Hover(color)),
                ToolTip = hex
            };
            AutomationProperties.SetName(swatch, $"卡片底色 {hex}");
            swatch.Click += (_, _) => SetCardColor(color);
            CardColorPalette.Children.Add(swatch);
        }

        ColorPickerSurface.MouseLeftButtonDown += ColorPadMouseDown;
        ColorPickerSurface.MouseMove += ColorPadMouseMove;
        ColorPickerSurface.MouseLeftButtonUp += ColorPadMouseUp;
        ColorPickerSurface.LostMouseCapture += (_, _) => FinishColorPick();
        ColorPickerSurface.SizeChanged += (_, _) => UpdatePickerThumbs();

        HueBarSurface.MouseLeftButtonDown += HueBarMouseDown;
        HueBarSurface.MouseMove += HueBarMouseMove;
        HueBarSurface.MouseLeftButtonUp += HueBarMouseUp;
        HueBarSurface.LostMouseCapture += (_, _) => FinishHuePick();
        HueBarSurface.SizeChanged += (_, _) => UpdatePickerThumbs();

        ApplyAccentColorButton.Click += (_, _) => ApplyAccentColorInput();
        AccentColorInput.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter)
                return;
            e.Handled = true;
            ApplyAccentColorInput();
        };
        ResetAccentButton.Click += (_, _) => ResetThemeToDefault();

        CardFollowThemeButton.Click += (_, _) => FollowThemeCardColor();
        ApplyCardColorButton.Click += (_, _) => ApplyCardColorInput();
        CardColorInput.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter)
                return;
            e.Handled = true;
            ApplyCardColorInput();
        };

        var savedAccent = SavedAccentColor();
        var savedCard = SavedCustomCardColor();
        CardTheme.ApplyAccent(savedAccent, savedCard);
        SyncPickerFromColor(savedAccent);
        UpdateThemeUi(savedAccent, savedCard);
        RenderQuickPanelFolderSettings();
    }

    private void RenderQuickPanelFolderSettings()
    {
        QuickPanelFolderSettings.Children.Clear();
        var state = data.Current;
        var folders = state.Folders;
        QuickPanelFolderEmpty.Visibility = Visible(folders.Length == 0);
        if (folders.Length == 0)
            return;

        var selected = state.QuickPanelFolderIds is null
            ? folders.Select(folder => folder.Id).ToHashSet()
            : state.QuickPanelFolderIds.ToHashSet();

        var buttonStyle = (Style)FindResource("OutlineButton");
        foreach (var folder in folders)
        {
            var id = folder.Id;
            var active = selected.Contains(id);
            var pill = new Button
            {
                Content = folder.Name,
                Style = buttonStyle,
                MinHeight = 32,
                Padding = new Thickness(12, 4, 12, 4),
                Margin = new Thickness(0, 0, 8, 8),
                Tag = active ? "Active" : null,
                ToolTip = active ? "点击取消在快捷面板显示" : "点击添加到快捷面板顶部"
            };
            pill.Click += (_, _) => ToggleQuickPanelFolder(id);
            QuickPanelFolderSettings.Children.Add(pill);
        }
    }

    private void ToggleQuickPanelFolder(Guid folderId)
    {
        var state = data.Current;
        var current = state.QuickPanelFolderIds is null
            ? state.Folders.Select(folder => folder.Id).ToHashSet()
            : state.QuickPanelFolderIds.ToHashSet();

        if (!current.Add(folderId))
            current.Remove(folderId);

        var next = state.Folders.Where(folder => current.Contains(folder.Id)).Select(folder => folder.Id).ToArray();
        if (UpdateState(data => data with { QuickPanelFolderIds = next }, refreshFileViews: false))
        {
            RenderQuickPanelFolderSettings();
            quickPanel?.RefreshData();
        }
    }

    private Color SavedAccentColor() =>
        CardTheme.TryParse(data.Current.AccentColor, out var saved) ? saved : CardTheme.DefaultAccent;

    private Color? SavedCustomCardColor() =>
        CardTheme.TryParse(data.Current.CardColor, out var saved) ? saved : null;

    private void ColorPadMouseDown(object sender, MouseButtonEventArgs e)
    {
        draggingColorPad = true;
        ColorPickerSurface.CaptureMouse();
        UpdateFromColorPad(e.GetPosition(ColorPickerSurface));
    }

    private void ColorPadMouseMove(object sender, MouseEventArgs e)
    {
        if (draggingColorPad && e.LeftButton == MouseButtonState.Pressed)
            UpdateFromColorPad(e.GetPosition(ColorPickerSurface));
    }

    private void ColorPadMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!draggingColorPad)
            return;
        UpdateFromColorPad(e.GetPosition(ColorPickerSurface));
        ColorPickerSurface.ReleaseMouseCapture();
        FinishColorPick();
    }

    private void FinishColorPick()
    {
        if (!draggingColorPad)
            return;
        draggingColorPad = false;
        CommitAccentColor(CardTheme.FromHsv(pickerHue, pickerSaturation, pickerValue));
    }

    private void HueBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        draggingHueBar = true;
        HueBarSurface.CaptureMouse();
        UpdateFromHueBar(e.GetPosition(HueBarSurface));
    }

    private void HueBarMouseMove(object sender, MouseEventArgs e)
    {
        if (draggingHueBar && e.LeftButton == MouseButtonState.Pressed)
            UpdateFromHueBar(e.GetPosition(HueBarSurface));
    }

    private void HueBarMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!draggingHueBar)
            return;
        UpdateFromHueBar(e.GetPosition(HueBarSurface));
        HueBarSurface.ReleaseMouseCapture();
        FinishHuePick();
    }

    private void FinishHuePick()
    {
        if (!draggingHueBar)
            return;
        draggingHueBar = false;
        CommitAccentColor(CardTheme.FromHsv(pickerHue, pickerSaturation, pickerValue));
    }

    private void UpdateFromColorPad(Point point)
    {
        var width = Math.Max(1, ColorPickerSurface.ActualWidth);
        var height = Math.Max(1, ColorPickerSurface.ActualHeight);
        pickerSaturation = Math.Clamp(point.X / width, 0, 1);
        pickerValue = 1 - Math.Clamp(point.Y / height, 0, 1);
        PreviewPickerColor();
    }

    private void UpdateFromHueBar(Point point)
    {
        var height = Math.Max(1, HueBarSurface.ActualHeight);
        pickerHue = Math.Clamp(point.Y / height, 0, 1) * 360;
        if (pickerHue >= 360)
            pickerHue = 359.99;
        PreviewPickerColor();
    }

    private void PreviewPickerColor()
    {
        var accent = CardTheme.FromHsv(pickerHue, pickerSaturation, pickerValue);
        var customCard = SavedCustomCardColor();
        CardTheme.ApplyAccent(accent, customCard);
        UpdatePickerThumbs();
        UpdateThemeUi(accent, customCard);
    }

    private void SyncPickerFromColor(Color color)
    {
        CardTheme.ToHsv(color, out var h, out var s, out var v);
        if (s > 0.001)
            pickerHue = h;
        pickerSaturation = s;
        pickerValue = v;
        UpdatePickerThumbs();
    }

    private void UpdatePickerThumbs()
    {
        ColorPickerHueBase.Fill = CardTheme.CreateBrush(CardTheme.FromHsv(pickerHue, 1, 1));

        var padW = ColorPickerSurface.ActualWidth > 0 ? ColorPickerSurface.ActualWidth : 218;
        var padH = ColorPickerSurface.ActualHeight > 0 ? ColorPickerSurface.ActualHeight : 130;
        Canvas.SetLeft(ColorPickerThumb, pickerSaturation * padW - ColorPickerThumb.Width / 2);
        Canvas.SetTop(ColorPickerThumb, (1 - pickerValue) * padH - ColorPickerThumb.Height / 2);

        var hueH = HueBarSurface.ActualHeight > 0 ? HueBarSurface.ActualHeight : 130;
        Canvas.SetLeft(HueThumb, 0);
        Canvas.SetTop(HueThumb, Math.Clamp(pickerHue / 360.0 * hueH - HueThumb.Height / 2, 0, Math.Max(0, hueH - HueThumb.Height)));
    }

    private void ApplyAccentColorInput()
    {
        if (!CardTheme.TryParse(AccentColorInput.Text.Trim(), out var color))
        {
            Notify("请输入 #RRGGBB 格式的色号");
            AccentColorInput.Focus();
            AccentColorInput.SelectAll();
            return;
        }
        SetAccentColor(color);
    }

    private void SetAccentColor(Color color)
    {
        SyncPickerFromColor(color);
        CommitAccentColor(color);
    }

    private void CommitAccentColor(Color color)
    {
        var hex = ToHex(color);
        var customCard = SavedCustomCardColor();
        if (UpdateState(current => current with { AccentColor = hex }, refreshFileViews: false))
            CardTheme.ApplyAccent(color, customCard);
        UpdateThemeUi(SavedAccentColor(), SavedCustomCardColor());
    }

    private void ResetThemeToDefault()
    {
        if (UpdateState(current => current with { AccentColor = DefaultAccentColor, CardColor = null }, refreshFileViews: false))
        {
            CardTheme.ApplyAccent(CardTheme.DefaultAccent, customCard: null);
            SyncPickerFromColor(CardTheme.DefaultAccent);
        }
        UpdateThemeUi(SavedAccentColor(), SavedCustomCardColor());
    }

    private void FollowThemeCardColor()
    {
        var accent = SavedAccentColor();
        if (UpdateState(current => current with { CardColor = null }, refreshFileViews: false))
            CardTheme.ApplyAccent(accent, customCard: null);
        UpdateThemeUi(accent, SavedCustomCardColor());
    }

    private void ApplyCardColorInput()
    {
        if (!CardTheme.TryParse(CardColorInput.Text.Trim(), out var color))
        {
            Notify("请输入 #RRGGBB 格式的色号");
            CardColorInput.Focus();
            CardColorInput.SelectAll();
            return;
        }
        SetCardColor(color);
    }

    private void SetCardColor(Color color)
    {
        var hex = ToHex(color);
        if (UpdateState(current => current with { CardColor = hex }, refreshFileViews: false))
            CardTheme.Apply(color);
        UpdateThemeUi(SavedAccentColor(), SavedCustomCardColor());
    }

    private void UpdateThemeUi(Color accent, Color? customCard)
    {
        var accentHex = ToHex(accent);
        CurrentAccentColor.Text = accentHex;
        AccentPreviewHex.Text = accentHex;
        if (!AccentColorInput.IsKeyboardFocused)
            AccentColorInput.Text = accentHex;
        foreach (RadioButton swatch in AccentColorPalette.Children)
            swatch.IsChecked = swatch.Uid == accentHex;

        var activeCard = customCard ?? CardTheme.CardFromAccent(accent);
        var cardHex = ToHex(activeCard);
        CurrentCardColor.Text = customCard is null ? $"{cardHex} (跟随主题)" : cardHex;
        CardFollowThemeButton.Tag = customCard is null ? "Active" : null;
        if (!CardColorInput.IsKeyboardFocused)
            CardColorInput.Text = cardHex;
        foreach (RadioButton swatch in CardColorPalette.Children)
            swatch.IsChecked = customCard is not null && swatch.Uid == cardHex;
    }

    private static string ToHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
}
