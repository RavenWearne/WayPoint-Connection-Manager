using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;

namespace WayPoint.App;

internal sealed class ConnectionDuplicateScanDialog : Window
{
    private readonly Func<IReadOnlyList<ConnectionDuplicateCandidate>> captureSnapshot;
    private readonly CancellationTokenSource cancellation = new();
    private readonly TextBlock status;
    private readonly Button cancelButton;
    private bool scanComplete;

    internal IReadOnlyList<ConnectionDuplicateGroup>? Groups { get; private set; }
    internal Exception? ScanError { get; private set; }

    internal ConnectionDuplicateScanDialog(Window owner, Func<IReadOnlyList<ConnectionDuplicateCandidate>> captureSnapshot)
    {
        this.captureSnapshot = captureSnapshot ?? throw new ArgumentNullException(nameof(captureSnapshot));
        Owner = owner;
        Title = "Checking for duplicate connections";
        Width = 430;
        Height = 178;
        MinWidth = 390;
        MinHeight = 160;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "PanelBrush");

        var content = new StackPanel { Margin = new Thickness(22) };
        status = new TextBlock
        {
            Text = "Checking for duplicate connections...",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 14)
        };
        content.Children.Add(status);
        var progress = new ProgressBar { IsIndeterminate = true, Height = 7, MinHeight = 7, Margin = new Thickness(0, 0, 0, 16) };
        progress.SetResourceReference(Control.ForegroundProperty, "AccentBrush");
        content.Children.Add(progress);
        cancelButton = new Button { Content = "Cancel check", MinWidth = 104, MinHeight = 34, HorizontalAlignment = HorizontalAlignment.Right };
        cancelButton.Click += (_, _) => RequestCancellation();
        content.Children.Add(cancelButton);

        Content = content;
        Loaded += ScanLoaded;
        Closing += OnClosing;
    }

    private async void ScanLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            // Snapshot WPF-bound nodes on the UI thread. The grouping work uses only
            // captured strings and can run off-thread without touching the tree.
            IReadOnlyList<ConnectionDuplicateCandidate> snapshot = captureSnapshot();
            Groups = await Task.Run(() => ConnectionDuplicateScanner.FindDuplicates(snapshot, cancellation.Token), cancellation.Token);
            scanComplete = true;
            DialogResult = true;
        }
        catch (OperationCanceledException)
        {
            scanComplete = true;
            DialogResult = false;
        }
        catch (Exception ex)
        {
            ScanError = ex;
            scanComplete = true;
            DialogResult = false;
        }
    }

    private void RequestCancellation()
    {
        if (scanComplete || cancellation.IsCancellationRequested) return;
        cancellation.Cancel();
        cancelButton.IsEnabled = false;
        status.Text = "Cancelling duplicate check...";
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (scanComplete) return;
        e.Cancel = true;
        RequestCancellation();
    }

    protected override void OnClosed(EventArgs e)
    {
        cancellation.Dispose();
        base.OnClosed(e);
    }
}

internal sealed record ConnectionDuplicateResultRow(
    string Hostname,
    string Name,
    string Protocol,
    string Folder,
    string Disposition);

internal sealed class ConnectionDuplicateResultsDialog : Window
{
    private readonly ObservableCollection<ConnectionDuplicateResultRow> rows;
    private readonly ICollectionView view;
    private readonly TextBox searchBox;

    internal ConnectionDuplicateResultsDialog(
        Window owner,
        IReadOnlyList<ConnectionDuplicateGroup> groups,
        bool canDelete)
    {
        ArgumentNullException.ThrowIfNull(groups);
        Owner = owner;
        Title = "Duplicate connections";
        Width = Math.Min(1160, SystemParameters.WorkArea.Width - 48);
        Height = Math.Min(690, SystemParameters.WorkArea.Height - 104);
        MinWidth = Math.Min(820, Width);
        MinHeight = Math.Min(500, Height);
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "PanelBrush");

        rows = new ObservableCollection<ConnectionDuplicateResultRow>(groups.SelectMany(group =>
            group.Records.Select((record, index) => new ConnectionDuplicateResultRow(
                group.Host,
                record.Name,
                record.Protocol,
                record.FolderPath,
                index == 0 ? "Keep" : "Duplicate — will be removed"))));
        view = CollectionViewSource.GetDefaultView(rows);

        var root = new Grid { Margin = new Thickness(20) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        heading.Children.Add(new TextBlock
        {
            Text = $"{groups.Count:N0} duplicate hostname group{(groups.Count == 1 ? "" : "s")} found",
            FontSize = 19,
            FontWeight = FontWeights.SemiBold
        });
        var duplicateCount = groups.Sum(group => group.DuplicateCount);
        var subtitle = new TextBlock
        {
            Text = $"{duplicateCount:N0} duplicate connection{(duplicateCount == 1 ? "" : "s")} can be removed.",
            Margin = new Thickness(0, 5, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        subtitle.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        heading.Children.Add(subtitle);
        root.Children.Add(heading);

        searchBox = new TextBox
        {
            MinHeight = 36,
            Padding = new Thickness(8, 5, 8, 5),
            TextAlignment = TextAlignment.Left,
            ToolTip = "Search hostname, connection name, protocol, or folder",
            Margin = new Thickness(0, 0, 0, 10)
        };
        searchBox.SetResourceReference(AutomationProperties.NameProperty, "Search duplicate connections");
        searchBox.TextChanged += (_, _) => view.Refresh();
        view.Filter = FilterRow;
        Grid.SetRow(searchBox, 1);
        root.Children.Add(searchBox);

        var grid = new DataGrid
        {
            ItemsSource = view,
            AutoGenerateColumns = false,
            IsReadOnly = true,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            CanUserReorderColumns = true,
            CanUserResizeColumns = true,
            CanUserSortColumns = true,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
            RowHeight = 36,
            MinRowHeight = 32,
            EnableRowVirtualization = true,
            EnableColumnVirtualization = true,
            SelectionUnit = DataGridSelectionUnit.FullRow,
            SelectionMode = DataGridSelectionMode.Single,
            AlternationCount = 2,
            RowBackground = (Brush)owner.FindResource("WorkspaceBrush"),
            AlternatingRowBackground = (Brush)owner.FindResource("PanelBrush"),
            HorizontalGridLinesBrush = (Brush)owner.FindResource("BorderBrush"),
            VerticalGridLinesBrush = Brushes.Transparent,
            ColumnHeaderHeight = 36,
            BorderThickness = new Thickness(0)
        };
        ScrollViewer.SetCanContentScroll(grid, true);
        VirtualizingPanel.SetIsVirtualizing(grid, true);
        VirtualizingPanel.SetVirtualizationMode(grid, VirtualizationMode.Recycling);
        grid.SetResourceReference(BackgroundProperty, "WorkspaceBrush");
        grid.SetResourceReference(ForegroundProperty, "TextBrush");
        grid.SetResourceReference(BorderBrushProperty, "BorderBrush");

        var rowStyle = new Style(typeof(DataGridRow));
        rowStyle.Setters.Add(new Setter(Control.ForegroundProperty, owner.FindResource("TextBrush")));
        rowStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        var selectedRow = new Trigger { Property = DataGridRow.IsSelectedProperty, Value = true };
        selectedRow.Setters.Add(new Setter(Control.BackgroundProperty, owner.FindResource("AccentSoftBrush")));
        selectedRow.Setters.Add(new Setter(Control.BorderBrushProperty, owner.FindResource("AccentBrush")));
        rowStyle.Triggers.Add(selectedRow);
        grid.RowStyle = rowStyle;

        var cellStyle = new Style(typeof(DataGridCell));
        cellStyle.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        cellStyle.Setters.Add(new Setter(Control.ForegroundProperty, owner.FindResource("TextBrush")));
        cellStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        cellStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(7, 0, 7, 0)));
        grid.CellStyle = cellStyle;

        var headerStyle = new Style(typeof(DataGridColumnHeader));
        headerStyle.Setters.Add(new Setter(Control.BackgroundProperty, owner.FindResource("RaisedBrush")));
        headerStyle.Setters.Add(new Setter(Control.ForegroundProperty, owner.FindResource("MutedBrush")));
        headerStyle.Setters.Add(new Setter(Control.FontWeightProperty, FontWeights.SemiBold));
        headerStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0, 0, 0, 1)));
        headerStyle.Setters.Add(new Setter(Control.BorderBrushProperty, owner.FindResource("BorderBrush")));
        headerStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(9, 0, 9, 0)));
        grid.ColumnHeaderStyle = headerStyle;

        grid.Columns.Add(Column("Hostname", nameof(ConnectionDuplicateResultRow.Hostname), 175, star: true, minWidth: 130));
        grid.Columns.Add(Column("Connection", nameof(ConnectionDuplicateResultRow.Name), 185, star: true, minWidth: 130));
        grid.Columns.Add(Column("Protocol", nameof(ConnectionDuplicateResultRow.Protocol), 86));
        grid.Columns.Add(Column("Folder", nameof(ConnectionDuplicateResultRow.Folder), 210, star: true, minWidth: 140));
        grid.Columns.Add(Column("Action", nameof(ConnectionDuplicateResultRow.Disposition), 190, star: true, minWidth: 160));
        Grid.SetRow(grid, 2);
        root.Children.Add(grid);

        var footer = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var note = new TextBlock
        {
            Text = canDelete
                ? "Matching uses hostname only, regardless of protocol, username, or folder. WayPoint keeps the first connection in the tree for each hostname; the others go to the Recycle Bin or SQL archive and can be restored."
                : "Matching uses hostname only. This workspace is read-only, so duplicates can be reviewed but not removed.",
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 16, 0),
            MaxWidth = 690
        };
        note.SetResourceReference(TextBlock.ForegroundProperty, canDelete ? "MutedBrush" : "WarningBrush");
        footer.Children.Add(note);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Cancel", MinWidth = 96, MinHeight = 36, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var delete = new Button
        {
            Content = $"Delete {duplicateCount:N0} duplicate connection{(duplicateCount == 1 ? "" : "s")}",
            MinWidth = 150,
            MinHeight = 36,
            IsDefault = false,
            IsEnabled = canDelete && duplicateCount > 0,
            ToolTip = "Move duplicate connections to the Recycle Bin or SQL archive",
            Style = owner.FindResource("PrimaryButton") as Style
        };
        delete.Click += (_, _) => DialogResult = true;
        actions.Children.Add(cancel);
        actions.Children.Add(delete);
        Grid.SetColumn(actions, 1);
        footer.Children.Add(actions);
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        Content = root;
        Loaded += (_, _) => searchBox.Focus();
    }

    private bool FilterRow(object item)
    {
        if (item is not ConnectionDuplicateResultRow row) return false;
        string query = searchBox.Text.Trim();
        return query.Length == 0 ||
               row.Hostname.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               row.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               row.Protocol.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               row.Folder.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static DataGridTextColumn Column(string header, string path, double width, bool star = false, double? minWidth = null)
    {
        var column = new DataGridTextColumn
        {
            Header = header,
            Binding = new Binding(path),
            Width = star ? new DataGridLength(width, DataGridLengthUnitType.Star) : new DataGridLength(width),
            MinWidth = minWidth ?? width
        };
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding(path)));
        column.ElementStyle = style;
        return column;
    }
}
