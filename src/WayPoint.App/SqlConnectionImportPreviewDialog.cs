using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Automation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;

namespace WayPoint.App;

internal enum SqlImportPreviewStatus
{
    Ready,
    AlreadyExists,
    DuplicateInFile,
    Invalid
}

internal sealed record SqlImportPreviewRow(
    int RowNumber,
    string Name,
    string Protocol,
    string Host,
    string Folder,
    string Password,
    SqlImportPreviewStatus Status,
    string Details,
    SqlConnectionImportItem? Item)
{
    internal string StatusText => Status switch
    {
        SqlImportPreviewStatus.Ready => "Ready",
        SqlImportPreviewStatus.AlreadyExists => "Already exists",
        SqlImportPreviewStatus.DuplicateInFile => "Duplicate in file",
        _ => "Needs attention"
    };
}

/// <summary>A virtualized, filterable summary for large JSON imports. Password values are never exposed.</summary>
internal sealed class SqlConnectionImportPreviewDialog : Window
{
    private readonly ObservableCollection<SqlImportPreviewRow> rows;
    private readonly ICollectionView view;
    private readonly TextBox searchBox;
    private readonly ComboBox statusFilter;
    private readonly Button importButton;

    internal SqlConnectionImportPreviewDialog(
        Window owner,
        IReadOnlyList<SqlImportPreviewRow> previewRows,
        string destination,
        bool containsPasswords,
        bool usesPublicDefaultCredentialKey)
    {
        Owner = owner;
        Title = "Preview connection import";
        Width = Math.Min(1280, SystemParameters.WorkArea.Width - 64);
        Height = Math.Min(790, SystemParameters.WorkArea.Height - 64);
        MinWidth = Math.Min(900, Width);
        MinHeight = Math.Min(560, Height);
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "PanelBrush");

        rows = new ObservableCollection<SqlImportPreviewRow>(previewRows);
        view = CollectionViewSource.GetDefaultView(rows);
        var root = new Grid { Margin = new Thickness(22) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        heading.Children.Add(new TextBlock { Text = "Review before importing", FontSize = 20, FontWeight = FontWeights.SemiBold });
        var subtitle = new TextBlock
        {
            Text = $"{previewRows.Count:N0} records · Destination: {destination}",
            Margin = new Thickness(0, 5, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        subtitle.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        heading.Children.Add(subtitle);
        root.Children.Add(heading);

        int readyCount = previewRows.Count(row => row.Status == SqlImportPreviewStatus.Ready);
        int duplicateCount = previewRows.Count(row => row.Status is SqlImportPreviewStatus.AlreadyExists or SqlImportPreviewStatus.DuplicateInFile);
        int issueCount = previewRows.Count(row => row.Status == SqlImportPreviewStatus.Invalid);
        var summary = new UniformGrid { Rows = 1, Columns = 3, Margin = new Thickness(0, 0, 0, 12) };
        AddSummary(summary, "Ready to import", readyCount, "AccentBrush");
        AddSummary(summary, "Will be skipped", duplicateCount, "MutedBrush");
        AddSummary(summary, "Needs attention", issueCount, issueCount > 0 ? "AccentBrush" : "MutedBrush");
        Grid.SetRow(summary, 1);
        root.Children.Add(summary);

        var filters = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        filters.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        filters.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });
        searchBox = new TextBox { Margin = new Thickness(0, 0, 10, 0), MinHeight = 36, Padding = new Thickness(10, 7, 10, 7), ToolTip = "Search names, hosts, folders, and validation notes" };
        searchBox.SetResourceReference(AutomationProperties.NameProperty, "Search import preview");
        searchBox.TextChanged += (_, _) => view.Refresh();
        filters.Children.Add(searchBox);
        statusFilter = new ComboBox
        {
            MinHeight = 36,
            ItemsSource = new[] { "All statuses", "Ready", "Already exists", "Duplicate in file", "Needs attention" },
            SelectedIndex = 0
        };
        statusFilter.SelectionChanged += (_, _) => view.Refresh();
        Grid.SetColumn(statusFilter, 1);
        filters.Children.Add(statusFilter);
        Grid.SetRow(filters, 2);
        root.Children.Add(filters);

        view.Filter = FilterRow;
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
            BorderThickness = new Thickness(0),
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
        grid.Columns.Add(Column("#", nameof(SqlImportPreviewRow.RowNumber), 48));
        grid.Columns.Add(Column("Connection", nameof(SqlImportPreviewRow.Name), 185, star: true, minWidth: 125));
        grid.Columns.Add(Column("Protocol", nameof(SqlImportPreviewRow.Protocol), 74));
        grid.Columns.Add(Column("Host", nameof(SqlImportPreviewRow.Host), 160, star: true, minWidth: 115, showFullText: true));
        grid.Columns.Add(Column("Folder", nameof(SqlImportPreviewRow.Folder), 170, star: true, minWidth: 125, showFullText: true));
        grid.Columns.Add(Column("Password", nameof(SqlImportPreviewRow.Password), 82));
        grid.Columns.Add(Column("Status", nameof(SqlImportPreviewRow.StatusText), 118));
        grid.Columns.Add(Column("Details", nameof(SqlImportPreviewRow.Details), 240, star: true, minWidth: 150, showFullText: true));
        Grid.SetRow(grid, 3);
        root.Children.Add(grid);

        var footer = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var note = new TextBlock
        {
            Text = GetCredentialNote(containsPasswords, usesPublicDefaultCredentialKey),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 16, 0),
            MaxWidth = 760
        };
        note.SetResourceReference(TextBlock.ForegroundProperty, usesPublicDefaultCredentialKey ? "WarningBrush" : "MutedBrush");
        footer.Children.Add(note);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Cancel", MinWidth = 96, MinHeight = 36, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        importButton = new Button
        {
            Content = $"Import {readyCount:N0} ready",
            MinWidth = 126,
            MinHeight = 36,
            IsDefault = true,
            IsEnabled = readyCount > 0,
            Style = owner.FindResource("PrimaryButton") as Style
        };
        importButton.Click += (_, _) => DialogResult = true;
        actions.Children.Add(cancel);
        actions.Children.Add(importButton);
        Grid.SetColumn(actions, 1);
        footer.Children.Add(actions);
        Grid.SetRow(footer, 4);
        root.Children.Add(footer);

        Content = root;
        Loaded += (_, _) => searchBox.Focus();
    }

    internal IReadOnlyList<SqlConnectionImportItem> ReadyItems => rows
        .Where(row => row.Status == SqlImportPreviewStatus.Ready && row.Item is not null)
        .Select(row => row.Item!)
        .ToArray();

    internal int DuplicateCount => rows.Count(row => row.Status is SqlImportPreviewStatus.AlreadyExists or SqlImportPreviewStatus.DuplicateInFile);
    internal int InvalidCount => rows.Count(row => row.Status == SqlImportPreviewStatus.Invalid);

    private bool FilterRow(object item)
    {
        if (item is not SqlImportPreviewRow row) return false;
        string selectedStatus = statusFilter.SelectedItem as string ?? "All statuses";
        if (selectedStatus switch
            {
                "Ready" => row.Status != SqlImportPreviewStatus.Ready,
                "Already exists" => row.Status != SqlImportPreviewStatus.AlreadyExists,
                "Duplicate in file" => row.Status != SqlImportPreviewStatus.DuplicateInFile,
                "Needs attention" => row.Status != SqlImportPreviewStatus.Invalid,
                _ => false
            }) return false;

        string search = searchBox.Text.Trim();
        return search.Length == 0 || row.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            row.Host.Contains(search, StringComparison.OrdinalIgnoreCase) || row.Folder.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            row.Details.Contains(search, StringComparison.OrdinalIgnoreCase) || row.Protocol.Contains(search, StringComparison.OrdinalIgnoreCase);
    }

    private static DataGridTextColumn Column(string header, string path, double width, bool star = false, double? minWidth = null, bool showFullText = false)
    {
        var column = new DataGridTextColumn
        {
            Header = header,
            Binding = new Binding(path),
            Width = star ? new DataGridLength(width, DataGridLengthUnitType.Star) : new DataGridLength(width),
            MinWidth = minWidth ?? width
        };
        if (showFullText)
        {
            var style = new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding(path)));
            column.ElementStyle = style;
        }
        return column;
    }

    private static TextBlock AddSummary(Panel panel, string label, int count, string foregroundResource)
    {
        var border = new Border { Padding = new Thickness(13, 9, 13, 9), Margin = new Thickness(0, 0, 8, 0), CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1) };
        border.SetResourceReference(Border.BackgroundProperty, "WorkspaceBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var value = new TextBlock { Text = count.ToString("N0"), FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 8, 0) };
        value.SetResourceReference(TextBlock.ForegroundProperty, foregroundResource);
        content.Children.Add(value);
        var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        text.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        content.Children.Add(text);
        border.Child = content;
        panel.Children.Add(border);
        return value;
    }

    private static string GetCredentialNote(bool containsPasswords, bool usesPublicDefaultCredentialKey)
    {
        if (usesPublicDefaultCredentialKey)
            return "This database still uses mRemoteNG's public default credential key. WayPoint will preserve it; passwords imported here remain decryptable by anyone who knows that default key.";
        return containsPasswords
            ? "Password values are hidden in this preview and will be encrypted for SQL storage. Keep the selected JSON file private and remove it when no longer needed."
            : "The preview uses the current SQL tree. WayPoint checks for duplicates again in the write transaction.";
    }
}
