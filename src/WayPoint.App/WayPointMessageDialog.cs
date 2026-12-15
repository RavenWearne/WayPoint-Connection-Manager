using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace WayPoint.App;

/// <summary>WayPoint themed, keyboard accessible replacement for stock message boxes.</summary>
internal static class WayPointMessageDialog
{
    internal sealed record Choice(string Label, MessageBoxResult Result, bool Primary = false, bool Cancel = false);

    public static MessageBoxResult Show(Window owner, string message, string caption,
        MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.None)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(caption);

        var choices = GetChoices(buttons);
        MessageBoxResult result = GetCloseResult(buttons);
        var dialog = new Window
        {
            Owner = owner,
            Title = caption,
            Width = Math.Clamp(owner.ActualWidth * 0.42, 420, 540),
            MinWidth = 400,
            MinHeight = 165,
            MaxWidth = 680,
            MaxHeight = SystemParameters.WorkArea.Height * 0.82,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = owner.IsVisible ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            AllowsTransparency = false,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            FontFamily = new FontFamily("Segoe UI Variable, Segoe UI"),
            FontSize = 13
        };
        AutomationProperties.SetName(dialog, caption);
        AutomationProperties.SetHelpText(dialog, message);
        System.Windows.Shell.WindowChrome.SetWindowChrome(dialog, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = 42,
            ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(10),
            UseAeroCaptionButtons = false
        });

        bool dark = Application.Current?.Resources["TextBrush"] is SolidColorBrush textBrush && textBrush.Color.R > 128;
        dialog.SourceInitialized += (_, _) => WindowBackdrop.Apply(dialog, dark, WindowBackdrop.TransientWindowMaterial);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(42) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var titleBar = new Border { Padding = new Thickness(16, 0, 8, 0), BorderThickness = new Thickness(0, 0, 0, 1) };
        titleBar.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        titleBar.Background = Brushes.Transparent;
        titleBar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && FindVisualParent<Button>(source) is not null) return;
            if (e.LeftButton == MouseButtonState.Pressed) dialog.DragMove();
        };
        var header = new DockPanel { LastChildFill = true };
        var close = new Button { Content = "×", ToolTip = "Close", Padding = new Thickness(12, 3, 12, 3) };
        close.SetResourceReference(FrameworkElement.StyleProperty, "QuietButton");
        AutomationProperties.SetName(close, "Close dialog");
        System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(close, true);
        bool closeActionStarted = false;
        void CloseDialog()
        {
            if (closeActionStarted) return;
            closeActionStarted = true;
            result = GetCloseResult(buttons);
            dialog.DialogResult = true;
        }
        close.PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            CloseDialog();
        };
        close.Click += (_, _) => CloseDialog();
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        var brand = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var mark = new System.Windows.Shapes.Path
        {
            Width = 19,
            Height = 19,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 0, 9, 0),
            Data = Geometry.Parse("M2,4 L7,17 L11,8 L15,17 L20,4"),
            StrokeThickness = 2.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };
        mark.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "AccentBrush");
        brand.Children.Add(mark);
        var title = new TextBlock { Text = caption, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        brand.Children.Add(title);
        header.Children.Add(brand);
        titleBar.Child = header;
        root.Children.Add(titleBar);

        var body = new Grid { Margin = new Thickness(22, 20, 22, 18) };
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var iconData = GetIcon(image);
        if (iconData.HasValue)
        {
            var (glyph, brush) = iconData.Value;
            var icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 22, Margin = new Thickness(0, 1, 10, 0), VerticalAlignment = VerticalAlignment.Top };
            if (brush is not null) icon.Foreground = brush;
            else icon.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            AutomationProperties.SetName(icon, image.ToString());
            body.Children.Add(icon);
        }

        var messageText = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 2) };
        messageText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        var messageScroll = new ScrollViewer { Content = messageText, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, MaxHeight = Math.Max(110, SystemParameters.WorkArea.Height * 0.48) };
        Grid.SetColumn(messageScroll, 1);
        body.Children.Add(messageScroll);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        Grid.SetRow(actions, 1);
        Grid.SetColumnSpan(actions, 2);
        foreach (var choice in choices)
        {
            var button = new Button { Content = choice.Label, MinWidth = 84, MinHeight = 34, Margin = new Thickness(6, 0, 0, 0), IsDefault = choice.Primary, IsCancel = choice.Cancel };
            if (choice.Primary) button.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
            AutomationProperties.SetName(button, choice.Label);
            button.Click += (_, _) => { result = choice.Result; dialog.DialogResult = true; };
            actions.Children.Add(button);
        }
        body.Children.Add(actions);

        var bodyFrame = new Border { Child = body, CornerRadius = new CornerRadius(0, 0, 9, 9), ClipToBounds = true };
        bodyFrame.SetResourceReference(Border.BackgroundProperty, "DialogSurfaceBrush");
        Grid.SetRow(bodyFrame, 1);
        root.Children.Add(bodyFrame);

        var frame = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), ClipToBounds = true, SnapsToDevicePixels = true, Child = root };
        frame.SetResourceReference(Border.BackgroundProperty, "DialogSurfaceBrush");
        frame.SetResourceReference(Border.BorderBrushProperty, "DialogFrameBrush");
        if (Application.Current?.Resources["DialogShadow"] is System.Windows.Media.Effects.Effect shadow) frame.Effect = shadow;
        dialog.Content = frame;
        dialog.ShowDialog();
        return result;
    }

    internal static Choice[] GetChoices(MessageBoxButton buttons) => buttons switch
    {
        MessageBoxButton.OK => [new("OK", MessageBoxResult.OK, Primary: true)],
        MessageBoxButton.OKCancel => [new("OK", MessageBoxResult.OK, Primary: true), new("Cancel", MessageBoxResult.Cancel, Cancel: true)],
        MessageBoxButton.YesNo => [new("Yes", MessageBoxResult.Yes, Primary: true), new("No", MessageBoxResult.No, Cancel: true)],
        MessageBoxButton.YesNoCancel => [new("Yes", MessageBoxResult.Yes, Primary: true), new("No", MessageBoxResult.No), new("Cancel", MessageBoxResult.Cancel, Cancel: true)],
        _ => throw new ArgumentOutOfRangeException(nameof(buttons), buttons, "This message dialog button set is not supported.")
    };

    internal static MessageBoxResult GetCloseResult(MessageBoxButton buttons) => buttons switch
    {
        MessageBoxButton.YesNo => MessageBoxResult.No,
        MessageBoxButton.YesNoCancel or MessageBoxButton.OKCancel => MessageBoxResult.Cancel,
        _ => MessageBoxResult.OK
    };

    private static (string Glyph, Brush? Color)? GetIcon(MessageBoxImage image) => image switch
    {
        MessageBoxImage.Error or MessageBoxImage.Hand or MessageBoxImage.Stop => ("\uE783", Brushes.IndianRed),
        MessageBoxImage.Warning or MessageBoxImage.Exclamation => ("\uE7BA", Brushes.DarkOrange),
        MessageBoxImage.Question => ("\uE897", null),
        MessageBoxImage.Information or MessageBoxImage.Asterisk => ("\uE946", null),
        _ => null
    };

    private static T? FindVisualParent<T>(DependencyObject child) where T : DependencyObject
    {
        DependencyObject? current = child;
        while (current is not null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }
}
