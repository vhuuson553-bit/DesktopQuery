using System.Windows;

namespace DesktopSearch;

internal sealed record DeletePreviewItem(string Name, string Location, string Glyph, string FullPath);

internal partial class DeleteConfirmationDialog : Window
{
    public DeleteConfirmationDialog(string heading, string description, string confirmLabel,
        IReadOnlyList<DeletePreviewItem> items, string? detail = null)
    {
        InitializeComponent();
        Title = heading;
        HeadingText.Text = heading;
        DescriptionText.Text = confirmLabel == "移入回收站" ? "移入回收站，可从回收站还原。" : description;
        PreviewList.ItemsSource = items;
        ConfirmButton.Content = confirmLabel;
        if (detail is not null)
        {
            DetailText.Text = detail;
            DetailText.Visibility = Visibility.Visible;
        }
    }

    private void HeaderDragMove(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed)
            DragMove();
    }

    private void ConfirmClick(object sender, RoutedEventArgs e) => DialogResult = true;
}
