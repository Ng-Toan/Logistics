using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;

namespace Logistics.Admin.Wpf.Views.Schedules;

internal static class ScheduleDialogLayout
{
    public static TextBlock Build(Window window, string heading, string hint, StackPanel fields, RoutedEventHandler save)
    {
        window.Width = 580;
        window.SizeToContent = SizeToContent.Height;
        window.MaxHeight = Math.Max(300, SystemParameters.WorkArea.Height - 24);
        window.ResizeMode = ResizeMode.NoResize;
        window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        window.FontFamily = new FontFamily("Segoe UI");
        window.FontSize = 14;
        window.Language = XmlLanguage.GetLanguage("vi-VN");
        window.Background = new SolidColorBrush(Color.FromRgb(245,247,251));
        window.Resources.MergedDictionaries.Add(new() { Source = new Uri("/Logistics.Admin.Wpf;component/Views/Quotes/QuoteStyles.xaml",UriKind.Relative) });
        window.Resources.MergedDictionaries.Add(new() { Source = new Uri("/Logistics.Admin.Wpf;component/Views/Quotes/QuoteListStyles.xaml",UriKind.Relative) });
        NameScope.SetNameScope(window,new NameScope());
        var root = new Grid();
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new() { Height = new GridLength(1,GridUnitType.Star) });
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var header = new StackPanel { Margin = new Thickness(24,22,24,16) };
        header.Children.Add(new TextBlock { Text = heading, FontSize = 23, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        header.Children.Add(new TextBlock { Text = hint, Style = (Style)window.FindResource("Hint"), Margin = new Thickness(0,6,0,0) });
        root.Children.Add(header);
        var error = new TextBlock { Foreground = new SolidColorBrush(Color.FromRgb(180,35,24)), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0,10,0,0) };
        Name(window,"FormError",error);
        var body = new StackPanel();body.Children.Add(fields);body.Children.Add(error);
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new Border { Style = (Style)window.FindResource("Card"), Margin = new Thickness(24,0,24,16), VerticalAlignment = VerticalAlignment.Top, Child = body } };
        Grid.SetRow(scroll,1);root.Children.Add(scroll);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Hủy", Tag = "Dismiss24", IsCancel = true, Height = 40, Margin = new Thickness(0,0,8,0), Style = (Style)window.FindResource("WorkspaceToolbarButton") };
        var confirm = new Button { Content = "Lưu", Tag = "Save24", IsDefault = true, Height = 40, Style = (Style)window.FindResource("WorkspacePrimaryButton") };
        Name(window,"SaveScheduleButton",confirm);confirm.Click += save;
        buttons.Children.Add(cancel);buttons.Children.Add(confirm);
        var footer = new Border { Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(220,229,241)), BorderThickness = new Thickness(0,1,0,0), Padding = new Thickness(24,14,24,14), Child = buttons };
        Grid.SetRow(footer,2);root.Children.Add(footer);window.Content = root;
        return error;
    }

    public static void Field(Window window, Panel panel, string label, string name, Control control)
    {
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0,10,0,5) });
        control.MinHeight = 38;
        if (control is ComboBox combo) { combo.Style = (Style)window.FindResource("QuoteStatusSelector"); combo.DisplayMemberPath = "Label"; }
        Name(window,name,control);panel.Children.Add(control);
    }
    public static void Name(Window window, string name, FrameworkElement element) { element.Name = name; window.RegisterName(name,element); }
    public static void Error(TextBlock error, string? message) { error.Text = message ?? ""; error.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible; }
}
