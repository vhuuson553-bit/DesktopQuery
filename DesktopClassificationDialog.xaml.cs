using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace DesktopSearch;

internal partial class DesktopClassificationDialog : Window
{
    private readonly PreviewRow[] rows;
    private readonly string desktop;

    public DesktopClassification.MoveRequest[] Requests { get; private set; } = [];

    public DesktopClassificationDialog(DesktopClassification.Candidate[] candidates, string desktop)
    {
        this.desktop = desktop;
        InitializeComponent();
        rows = candidates.Select(file => new PreviewRow(file, desktop)).ToArray();
        foreach (var row in rows)
            row.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(PreviewRow.Include))
                    RefreshSelection();
            };
        Files.ItemsSource = rows;
        RefreshSelection();
    }

    private void BrowseDestinationClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PreviewRow row })
            return;

        var current = row.Destination is { } selected ? Path.Combine(desktop, selected) : desktop;
        var picker = new OpenFolderDialog
        {
            Title = "选择归档目标文件夹",
            RootDirectory = desktop,
            InitialDirectory = Directory.Exists(current) ? current : desktop
        };
        if (picker.ShowDialog(this) != true)
            return;

        var relative = Path.GetRelativePath(desktop, picker.FolderName);
        if (DesktopClassification.IsDesktopSubfolder(relative) && DesktopClassification.HasDestinationConflict(desktop, relative, row.Name))
        {
            SelectionSummary.Text = "目标目录已有同名项目，请改选其他目录。";
            return;
        }
        if (!row.ChooseDestination(relative))
            SelectionSummary.Text = "该目录不在本次可移动的目标中，请选其他目录或重新归类。";
    }

    private void RefreshSelection()
    {
        var count = rows.Count(row => row.Include);
        SelectionSummary.Text = $"已选 {count} / {rows.Length} 项";
        ConfirmButton.IsEnabled = count > 0;
    }

    private void HeaderDragMove(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed)
            DragMove();
    }

    private void CancelClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private void ConfirmClick(object sender, RoutedEventArgs e)
    {
        Requests = rows.Where(row => row.Include && row.Destination is not null)
            .Select(row => new DesktopClassification.MoveRequest(row.File, row.Destination!)).ToArray();
        if (Requests.Length > 0)
            DialogResult = true;
    }

    private sealed class PreviewRow : INotifyPropertyChanged
    {
        private const int QuickChoiceLimit = 14;
        private string? destination;
        private string? browsedFolder;
        private bool include;

        private readonly string desktop;

        public PreviewRow(DesktopClassification.Candidate file, string desktop)
        {
            this.desktop = desktop;
            File = file;
            destination = file.SuggestedFolder;
            include = destination is not null;
            var recommended = file.ModelContext?.Folders.Select(folder => folder.Path) ?? file.AvailableFolders;
            QuickFolders = new(new[] { destination }.OfType<string>().Concat(recommended)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(QuickChoiceLimit)
                .Select(path => new DestinationOption(
                    path,
                    string.Equals(path, file.SuggestedFolder, StringComparison.OrdinalIgnoreCase),
                    !Directory.Exists(Path.Combine(desktop, path)))));
        }

        public DesktopClassification.Candidate File { get; }
        public string Name => File.Name;
        public string Hint => File.Hint;
        public ObservableCollection<DestinationOption> QuickFolders { get; }
        public bool HasAvailableFolders => File.AvailableFolders.Length > 0;
        public bool HasDestination => destination is not null;

        public event PropertyChangedEventHandler? PropertyChanged;

        public bool ChooseDestination(string relativePath)
        {
            if (!DesktopClassification.IsDesktopSubfolder(relativePath))
                return false;
            var folder = File.AvailableFolders.FirstOrDefault(path => path.Equals(relativePath, StringComparison.OrdinalIgnoreCase));
            if (folder is null)
            {
                var fullPath = Path.Combine(desktop, relativePath);
                if (!Directory.Exists(fullPath) || DesktopClassification.HasDestinationConflict(desktop, relativePath, File.Name))
                    return false;
                folder = relativePath;
            }
            var quick = QuickFolders.FirstOrDefault(item => item.RelativePath.Equals(folder, StringComparison.OrdinalIgnoreCase));
            if (quick is not null)
            {
                Destination = quick.RelativePath;
                return true;
            }

            var previous = browsedFolder;
            browsedFolder = folder;
            QuickFolders.Add(new DestinationOption(folder, false, !Directory.Exists(Path.Combine(desktop, folder))));
            Destination = folder;
            if (previous is not null && QuickFolders.FirstOrDefault(item => item.RelativePath.Equals(previous, StringComparison.OrdinalIgnoreCase)) is { } oldItem)
                QuickFolders.Remove(oldItem);
            return true;
        }

        public string? Destination
        {
            get => destination;
            set
            {
                if (value == destination)
                    return;
                var hadDestination = HasDestination;
                destination = value;
                if (!HasDestination || !hadDestination)
                    Include = HasDestination;
                PropertyChanged?.Invoke(this, new(nameof(Destination)));
                PropertyChanged?.Invoke(this, new(nameof(HasDestination)));
            }
        }

        public bool Include
        {
            get => include;
            set
            {
                var next = value && HasDestination;
                if (next == include)
                    return;
                include = next;
                PropertyChanged?.Invoke(this, new(nameof(Include)));
            }
        }
    }

    internal sealed class DestinationOption
    {
        public DestinationOption(string relativePath, bool isRecommended, bool isNewFolder = false)
        {
            RelativePath = relativePath;
            IsRecommended = isRecommended;
            IsNewFolder = isNewFolder;
            var parts = relativePath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            FolderName = parts.Length > 0 ? parts[^1] : relativePath;
            Breadcrumb = parts.Length > 1 ? string.Join(" › ", parts[..^1]) : string.Empty;
        }

        public string RelativePath { get; }
        public string FolderName { get; }
        public string Breadcrumb { get; }
        public bool IsRecommended { get; }
        public bool IsNewFolder { get; }
        public Visibility BreadcrumbVisibility => string.IsNullOrEmpty(Breadcrumb) ? Visibility.Collapsed : Visibility.Visible;
        public Visibility RecommendedVisibility => IsRecommended ? Visibility.Visible : Visibility.Collapsed;
        public Visibility NewFolderVisibility => IsNewFolder ? Visibility.Visible : Visibility.Collapsed;
    }
}
