using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;

namespace Logistics.Admin.Wpf.Views.Trips;

internal static class TripDetailUi
{
    public static void Install(FrameworkElement target)
    {
        target.Resources.MergedDictionaries.Add(new(){Source=new Uri("/Logistics.Admin.Wpf;component/Views/Trips/TripDetailStyles.xaml",UriKind.Relative)});
        target.Language=XmlLanguage.GetLanguage("vi-VN");
        if(target is Control control){control.FontFamily=new FontFamily("Segoe UI");control.FontSize=14;control.Background=new SolidColorBrush(Color.FromRgb(245,247,251));}
    }
    public static StackPanel Section(Panel parent,string title)
    {
        var fields=new StackPanel();fields.Children.Add(new TextBlock{Text=title,Style=(Style)parent.FindResource("TripDetailHeading")});
        parent.Children.Add(new Border{Style=(Style)parent.FindResource("TripDetailCard"),Child=fields});return fields;
    }
    public static TextBlock Text(string text,bool hint=false)=>new(){Text=text,TextWrapping=TextWrapping.Wrap,FontSize=14,
        Foreground=new SolidColorBrush(hint?Color.FromRgb(100,116,139):Color.FromRgb(23,32,51)),Margin=new(0,5,0,6)};
    public static void Facts(Panel parent,params (string Label,string Value)[] facts)
    {
        var rows=new Grid();rows.ColumnDefinitions.Add(new(){Width=GridLength.Auto});rows.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});
        foreach(var (label,value) in facts)
        {
            var row=rows.RowDefinitions.Count;rows.RowDefinitions.Add(new(){Height=GridLength.Auto});
            var caption=Text(label,true);caption.Margin=new(0,5,20,6);var content=Text(value);Grid.SetRow(caption,row);Grid.SetRow(content,row);Grid.SetColumn(content,1);rows.Children.Add(caption);rows.Children.Add(content);
        }
        parent.Children.Add(rows);
    }
    public static void Button(Button button,string icon,bool primary=false)
    {
        button.SetResourceReference(FrameworkElement.StyleProperty,primary?"TripDetailPrimaryButton":"TripDetailButton");
        button.Tag=Enum.Parse<global::Wpf.Ui.Controls.SymbolRegular>(icon);
    }
    public static IEnumerable<Button> Buttons(DependencyObject root)
    {
        if(root is Button button)yield return button;
        foreach(var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())foreach(var nested in Buttons(child))yield return nested;
    }
    public static string Number(decimal value)=>RedeliveryPresentation.Number(value);
}
