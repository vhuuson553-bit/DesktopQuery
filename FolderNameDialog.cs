using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DesktopSearch;

internal sealed class FolderNameDialog : Window
{
    private readonly TextBox input;
    private readonly TextBlock error;
    private readonly Func<string, string?> validate;
    public string FolderName => input.Text.Trim();

    public FolderNameDialog(string title, string initialName, Func<string, bool> exists)
        : this(title, "收藏夹名称", initialName, 40, candidate => exists(candidate) ? "已有同名收藏夹。" : null)
    {
    }

    public FolderNameDialog(string title, string label, string initialName, int maxLength, Func<string, string?> validate)
    {
        this.validate = validate;
        Title = title;
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        UseLayoutRounding = true;
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");
        FontSize = 13;
        Foreground = (Brush)FindResource("Ink");

        var paper = (Brush)FindResource("Paper");
        var outline = (Brush)FindResource("Border");
        var accent = (Brush)FindResource("Accent");
        var body = new StackPanel();
        var header = new DockPanel { LastChildFill = true, Background = Brushes.Transparent };
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed)
                DragMove();
        };
        var closeBtn = new Button
        {
            Style = (Style)FindResource("QuietButton"),
            Width = 28,
            Height = 28,
            MinHeight = 28,
            Padding = new Thickness(0),
            IsCancel = true,
            ToolTip = "关闭",
            VerticalAlignment = VerticalAlignment.Top,
            Content = new SvgIcon { Glyph = "close", Width = 14, Height = 14, IsHitTestVisible = false }
        };
        DockPanel.SetDock(closeBtn, Dock.Right);
        header.Children.Add(closeBtn);
        var titleStack = new StackPanel();
        titleStack.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold });
        titleStack.Children.Add(new TextBlock
        {
            Text = label,
            Style = (Style)FindResource("Muted"),
            Margin = new Thickness(0, 4, 0, 12),
            TextWrapping = TextWrapping.Wrap
        });
        header.Children.Add(titleStack);
        body.Children.Add(header);
        input = new TextBox
        {
            Text = initialName,
            MaxLength = maxLength,
            MinHeight = 32,
            Padding = new Thickness(8, 0, 8, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            Foreground = Foreground,
            BorderThickness = new Thickness(0)
        };
        AutomationProperties.SetName(input, label);

        var inputFrameStyle = new Style(typeof(Border));
        inputFrameStyle.Setters.Add(new Setter(Border.BorderBrushProperty, outline));
        var inputFocused = new Trigger { Property = IsKeyboardFocusWithinProperty, Value = true };
        inputFocused.Setters.Add(new Setter(Border.BorderBrushProperty, accent));
        inputFrameStyle.Triggers.Add(inputFocused);
        body.Children.Add(new Border
        {
            Style = inputFrameStyle,
            Background = paper,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Child = input
        });

        error = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0xD6, 0x45, 0x45)),
            FontSize = 12,
            LineHeight = 16,
            Height = 32,
            Margin = new Thickness(0, 5, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);
        body.Children.Add(error);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 20, 0, 0)
        };
        buttons.Children.Add(new Button
        {
            Content = "取消", Height = 34, IsCancel = true, Style = (Style)FindResource("OutlineButton")
        });
        var save = new Button
        {
            Content = "保存", IsDefault = true, Style = CreatePrimaryButtonStyle(paper, accent),
            Margin = new Thickness(8, 0, 0, 0)
        };
        save.Click += (_, _) => Confirm();
        buttons.Children.Add(save);
        body.Children.Add(buttons);
        Content = new Border
        {
            Background = paper,
            BorderBrush = outline,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(20),
            Margin = new Thickness(14),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 24,
                ShadowDepth = 6,
                Opacity = 0.18,
                Color = Colors.Black
            },
            Child = body
        };
        Loaded += (_, _) =>
        {
            input.Focus();
            input.SelectAll();
        };
    }

    private Style CreatePrimaryButtonStyle(Brush paper, Brush accent)
    {
        var surface = new FrameworkElementFactory(typeof(Border), "Surface");
        surface.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        surface.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        surface.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
        surface.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        surface.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.ContentProperty, new TemplateBindingExtension(ContentControl.ContentProperty));
        presenter.SetValue(ContentPresenter.RecognizesAccessKeyProperty, true);
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        surface.AppendChild(presenter);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = surface };
        var hover = (Brush)FindResource("AccentInk");
        AddSurfaceTrigger(IsMouseOverProperty, true, Border.BackgroundProperty, hover);
        AddSurfaceTrigger(Button.IsPressedProperty, true, Border.BackgroundProperty, hover);
        AddSurfaceTrigger(IsKeyboardFocusedProperty, true, Border.BorderBrushProperty, paper);
        AddSurfaceTrigger(IsEnabledProperty, false, OpacityProperty, .45);

        return new Style(typeof(Button), (Style)FindResource("QuietButton"))
        {
            Setters =
            {
                new Setter(HeightProperty, 34d),
                new Setter(Control.BackgroundProperty, accent),
                new Setter(Control.ForegroundProperty, paper),
                new Setter(Control.FontWeightProperty, FontWeights.SemiBold),
                new Setter(Control.TemplateProperty, template)
            }
        };

        void AddSurfaceTrigger(DependencyProperty condition, bool value, DependencyProperty property, object nextValue)
        {
            var trigger = new Trigger { Property = condition, Value = value };
            trigger.Setters.Add(new Setter(property, nextValue, "Surface"));
            template.Triggers.Add(trigger);
        }
    }

    private void Confirm()
    {
        error.Text = FolderName.Length == 0 ? "请输入名称。" : validate(FolderName) ?? "";
        if (error.Text.Length == 0)
            DialogResult = true;
    }

    public static void ShowNotice(Window? owner, string title, string message)
    {
        var app = Application.Current;
        var paper = app?.TryFindResource("Paper") as Brush ?? Brushes.White;
        var border = app?.TryFindResource("Border") as Brush ?? Brushes.LightGray;
        var ink = app?.TryFindResource("Ink") as Brush ?? Brushes.Black;

        var dialog = new Window
        {
            Title = title,
            Width = 440,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            WindowStartupLocation = owner is not null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Owner = owner,
            UseLayoutRounding = true,
            FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI"),
            FontSize = 13,
            Foreground = ink
        };

        var stack = new StackPanel();
        var header = new DockPanel { LastChildFill = true, Background = Brushes.Transparent };
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed)
                dialog.DragMove();
        };
        var closeBtn = new Button
        {
            Width = 28,
            Height = 28,
            MinHeight = 28,
            Padding = new Thickness(0),
            IsCancel = true,
            ToolTip = "关闭",
            VerticalAlignment = VerticalAlignment.Top,
            Content = new SvgIcon { Glyph = "close", Width = 14, Height = 14, IsHitTestVisible = false }
        };
        if (app?.TryFindResource("QuietButton") is Style quietStyle)
            closeBtn.Style = quietStyle;
        DockPanel.SetDock(closeBtn, Dock.Right);
        header.Children.Add(closeBtn);
        header.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        stack.Children.Add(header);

        stack.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 18),
            LineHeight = 20
        });

        var okBtn = new Button
        {
            Content = "知道了",
            MinWidth = 88,
            Height = 34,
            IsDefault = true,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        if (app?.TryFindResource("PrimaryActionButton") is Style priStyle)
            okBtn.Style = priStyle;
        okBtn.Click += (_, _) => dialog.DialogResult = true;
        stack.Children.Add(okBtn);

        dialog.Content = new Border
        {
            Background = paper,
            BorderBrush = border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(20),
            Margin = new Thickness(14),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 24,
                ShadowDepth = 6,
                Opacity = 0.18,
                Color = Colors.Black
            },
            Child = stack
        };
        dialog.ShowDialog();
    }
}
