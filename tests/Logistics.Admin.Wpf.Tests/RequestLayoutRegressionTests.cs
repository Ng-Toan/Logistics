using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Threading;
using System.Windows.Media;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Requests;

namespace Logistics.Admin.Wpf.Tests;

public sealed partial class TransportRequestEditorValidationTests
{
    [Fact]
    public void StyledDateTimeInputsKeepNativeCalendarSelectionAndClearBehavior()=>OnSta(()=>
    {
        var picker=new RequestDateTimePicker{Clock=new EditorClock(),Text="2026-10-20 08:00",Height=40};
        var window=new Window{Content=picker,Width=560,Height=130,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            window.Show();window.UpdateLayout();
            var date=(DatePicker)picker.FindName("DatePart");var hour=(ComboBox)picker.FindName("HourPart");var minute=(ComboBox)picker.FindName("MinutePart");
            var clear=(Button)picker.FindName("ClearTimeButton");
            foreach(var input in new FrameworkElement[]{date,hour,minute,clear})Assert.Equal(40,input.ActualHeight);
            var toggle=(ToggleButton)hour.Template.FindName("InputToggle",hour);
            Assert.InRange(Math.Abs(toggle.ActualWidth-hour.ActualWidth),0,1);
            Assert.InRange(Math.Abs(toggle.ActualHeight-hour.ActualHeight),0,1);
            var button=(Button)date.Template.FindName("PART_Button",date);
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
            window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle,new Action(()=>{}));
            Assert.True(date.IsDropDownOpen);
            var popup=(Popup)date.Template.FindName("PART_Popup",date);Assert.True(popup.IsOpen);Assert.IsType<Calendar>(popup.Child);
            Assert.Equal("2026-10-20 08:00",picker.Text);
            date.IsDropDownOpen=false;
            hour.SelectedItem="22";minute.SelectedItem="01";Assert.Equal("2026-10-20 22:01",picker.Text);
            clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Empty(picker.Text);Assert.Null(date.SelectedDate);Assert.Equal(-1,hour.SelectedIndex);Assert.Equal(-1,minute.SelectedIndex);
        }
        finally{window.Close();}
    });

    private static IEnumerable<T> Visuals<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var nested in Visuals<T>(child)) yield return nested;
        }
    }
    private static void Layout(FrameworkElement element, double width = 800, double height = 600)
    {
        element.ApplyTemplate();
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
            System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(() => { }));
        element.UpdateLayout();
    }
    private static ResourceDictionary RequestResources() => (ResourceDictionary)System.Windows.Application.LoadComponent(
        new Uri("/Logistics.Admin.Wpf;component/Views/Requests/RequestStyles.xaml", UriKind.Relative));

    [Theory]
    [InlineData(700)]
    [InlineData(1050)]
    public void ActualListFilter_SearchAndStatusDoNotOverlap(double width) => OnSta(() =>
    {
        var view = new RequestView(new TransportRequestListViewModel(new Requests()));
        Layout(view, width);
        var search = (TextBox)view.FindName("RequestSearchBox");
        var status = (ComboBox)view.FindName("RequestStatusFilter");
        var searchBounds = search.TransformToAncestor(view).TransformBounds(new Rect(search.RenderSize));
        var statusBounds = status.TransformToAncestor(view).TransformBounds(new Rect(status.RenderSize));
        Assert.True(searchBounds.Right + 8 <= statusBounds.Left, $"Search={searchBounds}; Status={statusBounds}");
        Assert.InRange(Math.Abs(searchBounds.Top - statusBounds.Top), 0, 1);
        Assert.True(statusBounds.Right <= width);
    });

    [Fact]
    public void QuantityAndUnit_HaveRealRenderedGap() => OnSta(() =>
    {
        var resources = RequestResources();
        var grid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false,
            EnableRowVirtualization = false, EnableColumnVirtualization = false,
            ItemsSource = new[] { new { Quantity = 10, Unit = "kiện" } } };
        grid.Resources.MergedDictionaries.Add(resources);
        grid.Style = (Style)resources[typeof(DataGrid)];
        grid.BeginInit(); grid.EndInit();
        grid.Columns.Add(new DataGridTextColumn { Width = 100, Binding = new Binding("Quantity"),
            ElementStyle = (Style)resources["CenterText"], EditingElementStyle = (Style)resources["CenterEditor"] });
        grid.Columns.Add(new DataGridTextColumn { Width = 100, Binding = new Binding("Unit"),
            ElementStyle = (Style)resources["CellText"] });
        Layout(grid, 300, 180);
        Assert.True(Visuals<DataGridRow>(grid).Any(), $"Template={grid.Template}; Items={grid.Items.Count}; Visuals={string.Join(',', Visuals<FrameworkElement>(grid).Select(v => v.GetType().Name))}");
        var quantity = Visuals<TextBlock>(grid).Single(text => text.Text == "10");
        var unit = Visuals<TextBlock>(grid).Single(text => text.Text == "kiện");
        Assert.Equal(TextAlignment.Center, quantity.TextAlignment);
        var editor = new TextBox { Style = (Style)resources["CenterEditor"] };
        Assert.Equal(TextAlignment.Center, editor.TextAlignment);
        var quantityBounds = quantity.TransformToAncestor(grid).TransformBounds(new Rect(quantity.RenderSize));
        var unitBounds = unit.TransformToAncestor(grid).TransformBounds(new Rect(unit.RenderSize));
        Assert.True(unitBounds.Left - quantityBounds.Right >= 12,
            $"Quantity={quantityBounds}; Unit={unitBounds}");
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StopDetails_RowClickTogglesOnlyWhenTemplateExists(bool hasDetails) => OnSta(() =>
    {
        var resources = RequestResources();
        var grid = new DataGrid { AutoGenerateColumns = false, CanUserAddRows = false,
            EnableRowVirtualization = false, EnableColumnVirtualization = false,
            SelectionMode = DataGridSelectionMode.Single, RowDetailsVisibilityMode = DataGridRowDetailsVisibilityMode.Collapsed,
            ItemsSource = new[] { new { Name = "Điểm A" } } };
        grid.Resources.MergedDictionaries.Add(resources);
        grid.Style = (Style)resources[typeof(DataGrid)];
        grid.BeginInit(); grid.EndInit();
        RequestRowDetails.SetEnabled(grid, true);
        grid.Columns.Add(new DataGridTextColumn { Width = 150, Binding = new Binding("Name") });
        if (hasDetails) grid.RowDetailsTemplate = new DataTemplate { VisualTree = new FrameworkElementFactory(typeof(TextBox)) };
        Layout(grid, 400, 300);
        var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0);
        var label = Visuals<TextBlock>(row).Single(text => text.Text == "Điểm A");
        grid.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent, Source = label });
        Assert.Equal(hasDetails ? Visibility.Visible : Visibility.Collapsed, row.DetailsVisibility);
        if (hasDetails)
        {
            grid.UpdateLayout();
            var editor = Visuals<DataGridDetailsPresenter>(row).SelectMany(Visuals<TextBox>).Single();
            grid.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent, Source = editor });
            Assert.Equal(Visibility.Visible, row.DetailsVisibility);
        }
        grid.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent, Source = label });
        Assert.Equal(Visibility.Collapsed, row.DetailsVisibility);
        if (hasDetails) Assert.True(row.IsSelected);
    });

    [Fact]
    public void DatePicker_UsesNativeButtonWithArrowWithoutChangingDate() => OnSta(() =>
    {
        var picker = new RequestDateTimePicker { Text = "2026-10-20 08:00" };
        Layout(picker, 320, 40);
        picker.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        var date = (DatePicker)picker.FindName("DatePart");
        var button = Assert.IsType<Button>(date.Template.FindName("PART_Button", date));
        Assert.Equal(Visibility.Visible, button.Visibility);
        button.ApplyTemplate();
        Layout(picker, 320, 40);
        var arrow = Assert.IsType<System.Windows.Shapes.Path>(button.Template.FindName("DropDownArrow", button));
        var bounds = arrow.TransformToAncestor(date).TransformBounds(new Rect(arrow.RenderSize));
        Assert.InRange(Math.Abs(bounds.Top + bounds.Height / 2 - date.ActualHeight / 2), 0, 2);
        date.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });
        Assert.False(date.IsDropDownOpen); // No custom preview handler opening the popup before native click handling.
        Assert.Equal("2026-10-20 08:00", picker.Text);
    });
}
