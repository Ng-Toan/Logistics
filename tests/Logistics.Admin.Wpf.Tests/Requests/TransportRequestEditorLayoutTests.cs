using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Requests;
using System.Reflection;
using System.Text.Json;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls.Primitives;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows;

namespace Logistics.Admin.Wpf.Tests;

public sealed partial class TransportRequestEditorValidationTests
{
    [Fact]
    public void GeneralTabUsesStyledFieldsAndToolbarButtonsWithoutCustomerStatusBadges()=>OnSta(()=>
    {
        var requests=new Requests();var vm=Editor(requests);vm.SelectedCustomerId=1;
        var window=new TransportRequestEditorWindow(vm,confirmDiscard:()=>true){Width=1280,Height=800,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            window.Show();window.UpdateLayout();
            var summary=(Grid)window.FindName("CustomerSummaryPanel");
            Assert.Equal(4,summary.RowDefinitions.Count);
            var labels=Visuals<TextBlock>(summary).Select(t=>t.Text).ToArray();
            Assert.Contains("CUS000001",labels);Assert.Contains("Email",labels);
            Assert.DoesNotContain(labels,t=>t.Contains("Đang hoạt động")||t.Contains("Email đã xác minh")||t=="Trạng thái");
            var customer=(ComboBox)window.FindName("CustomerInput");Assert.Equal(40,customer.ActualHeight);
            var toggle=(ToggleButton)customer.Template.FindName("InputToggle",customer);
            Assert.InRange(Math.Abs(toggle.ActualWidth-customer.ActualWidth),0,1);
            Assert.InRange(Math.Abs(toggle.ActualHeight-customer.ActualHeight),0,1);
            foreach(var name in new[]{"CancelRequestButton","SaveDraftButton","SubmitRequestButton"})
            {
                var button=(Button)window.FindName(name);Assert.Equal(40,button.ActualHeight);Assert.NotNull(button.Tag);
                Assert.NotNull(button.Template.FindName("Surface",button));
            }
            Assert.Same(window.FindResource("WorkspacePrimaryButton"),((Button)window.FindName("SubmitRequestButton")).Style);
            Assert.Equal(0,requests.Calls);
        }
        finally{window.Close();}
    });

    [Fact]public void ClearSelectionButtonsOnlyClearSelectionAndDisableWhenEmpty()=>OnSta(()=>
    {
        var requests=new Requests();var vm=Editor(requests);ApprovedSample(vm);var lots=vm.CargoLots.ToArray();var stops=vm.Stops.ToArray();var weight=vm.CargoLots.Sum(l=>decimal.Parse(l.WeightKgText,System.Globalization.CultureInfo.InvariantCulture));
        var window=new TransportRequestEditorWindow(vm,confirmDiscard:()=>true){Width=1000,Height=700};
        try
        {
            window.Show();vm.SelectedTabIndex=2;window.UpdateLayout();window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle,new Action(()=>{}));
            var cargo=(Button)window.FindName("ClearCargoSelectionButton");Assert.True(cargo.IsEnabled);cargo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle,new Action(()=>{}));Assert.Null(vm.SelectedLot);Assert.False(cargo.IsEnabled);Assert.Equal(lots,vm.CargoLots);Assert.Equal(weight,vm.CargoLots.Sum(l=>decimal.Parse(l.WeightKgText,System.Globalization.CultureInfo.InvariantCulture)));
            window.Width=1280;window.Height=800;vm.SelectedTabIndex=1;window.UpdateLayout();var stop=(Button)window.FindName("ClearStopSelectionButton");Assert.True(stop.IsEnabled);stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle,new Action(()=>{}));Assert.Null(vm.SelectedStop);Assert.False(stop.IsEnabled);Assert.Equal(stops,vm.Stops);Assert.Equal(0,requests.Calls);
        }
        finally{window.Close();}
    });
    private static void ApprovedSample(TransportRequestEditorViewModel vm)
    {
        Fill(vm);vm.AddPickupCommand.Execute(null);
        for(var i=0;i<vm.Stops.Count;i++)
        {
            var stop=vm.Stops[i];stop.HandlingProvider="CUSTOMER";stop.ContactName=i<2?$"Kho mẫu {i+1}":"Trung tâm nhận mẫu";
            stop.ContactPhone="0901234567";
            stop.Address=$"Địa chỉ tổng hợp MẪU {i+1}, khu tiếp nhận hàng hóa, đường Giả Lập, Thành phố Hồ Chí Minh — địa chỉ dài dùng để kiểm tra xuống dòng và cuộn trong form.";
            stop.LatitudeText="10";stop.LongitudeText="106";
            stop.SetLocationReceipt("fixture-only");
        }
        var a=vm.CargoLots[0];a.CargoName="Gạo";a.QuantityText="10";a.Unit="bao";a.WeightKgText="250";a.VolumeM3Text="0.5";
        var b=vm.CargoLots[1];b.CargoName="Trái cây";b.QuantityText="50";b.Unit="thùng";b.WeightKgText="500";b.VolumeM3Text="2.5";
        a.PickupStopKey=vm.Stops[0].ClientKey;b.PickupStopKey=vm.Stops[1].ClientKey;
        a.DeliveryStopKey=b.DeliveryStopKey=vm.Stops[2].ClientKey;
        vm.Stops[0].WindowStartText="2026-10-20 08:00";vm.Stops[0].WindowEndText="2026-10-20 09:30";
        vm.Stops[0].Note="Ghi chú kiểm tra tổng hợp: liên hệ khu tiếp nhận trước khi vào kho; lối vào nằm phía sau nhà mẫu. Kiểm đếm đầy đủ, giữ hàng khô ráo. Đây là fixture kiểm giao diện, không phải địa điểm thật.";
        a.HandlingNote="Giữ khô ráo, xếp ngay ngắn. Dữ liệu fixture.";b.HandlingNote="Hàng dễ dập, không chồng quá cao.";
        vm.RequestedPickupText="2026-10-20 08:00";vm.RequestedDeliveryText="2026-10-20 16:30";
        vm.SelectedStop=vm.Stops[0];vm.SelectedLot=b;
    }
    private static Rect ApprovedBounds(FrameworkElement element,FrameworkElement root)=>element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));
    private static object ApprovedBoundsCheck(TransportRequestEditorWindow window,int tab)
    {
        WeightOnlyUiAssertions.NoVolumeFields(window);
        var root=(FrameworkElement)window.Content;var footer=(FrameworkElement)window.FindName("RequestFooter");var f=ApprovedBounds(footer,root);
        Assert.True(f.Height>=76);Assert.InRange(f.Right,0,root.ActualWidth+1);Assert.InRange(f.Bottom,0,root.ActualHeight+1);
        var buttons=new[]{"CancelRequestButton","SaveDraftButton","SubmitRequestButton"}.Select(n=>ApprovedBounds((FrameworkElement)window.FindName(n),root)).ToArray();
        foreach(var b in buttons){Assert.Equal(40,b.Height,1);Assert.True(b.Top>=f.Top+15);Assert.True(b.Bottom<=f.Bottom-15);Assert.True(b.Right<=f.Right-23);}
        Assert.Equal(10,buttons[1].Left-buttons[0].Right,1);Assert.Equal(10,buttons[2].Left-buttons[1].Right,1);
        var total=ApprovedBounds((FrameworkElement)window.FindName("FooterTotals"),root);Assert.True(total.Right<=buttons[0].Left-8);
        Assert.InRange(Math.Abs(total.Top+total.Height/2-buttons[0].Top-buttons[0].Height/2),0,1);
        double? scrollbarGap=null;
        if(tab>0)
        {
            var kind=tab==1?"Stop":"Cargo";var detail=(FrameworkElement)window.FindName(kind+"DetailPane");var sv=(FrameworkElement)window.FindName(kind+"DetailScroll");
            if(detail.Visibility==Visibility.Visible)
            {
                Assert.Equal("#FFFFFFFF",((Border)detail).Background.ToString());
                scrollbarGap=ApprovedBounds(sv,root).Right-ApprovedBounds(detail,root).Right;Assert.InRange(scrollbarGap.Value,0,18);
                var input=(FrameworkElement)window.FindName(tab==1?"StopContact":"CargoNameInput");
                var vm=(TransportRequestEditorViewModel)window.DataContext;
                var title=Visuals<TextBlock>(root).First(t=>t.Text==(tab==1?vm.SelectedStopHeading:vm.SelectedLotHeading));
                Assert.InRange(Math.Abs(ApprovedBounds(input,root).Left-ApprovedBounds(title,root).Left),0,1);
            }
        }
        return new{Width=root.ActualWidth,Height=root.ActualHeight,Footer=new{f.X,f.Y,f.Width,f.Height},Buttons=buttons.Select(b=>new{b.X,b.Y,b.Width,b.Height}),ScrollbarGap=scrollbarGap};
    }
    [Theory][InlineData(1000,700)][InlineData(1280,800)][InlineData(1920,1080)]
    public void ApprovedEditor_AllTabsEmptyAndFilled_HaveAlignedDetailsAndSafeFooter(int width,int height)=>OnSta(()=>
    {
        foreach(var filled in new[]{false,true})
        {
            var requests=new Requests();var vm=new TransportRequestEditorViewModel(requests,new Customers(),new EditorClock());
            vm.InitializeAsync().GetAwaiter().GetResult();if(filled){vm.SelectedCustomerId=1;ApprovedSample(vm);}
            var window=new TransportRequestEditorWindow(vm,confirmDiscard:()=>true);
            try
            {
                var root=(FrameworkElement)window.Content;
                for(var tab=0;tab<3;tab++)
                {
                    vm.SelectedTabIndex=tab;Layout(root,width,height);ApprovedBoundsCheck(window,tab);
                    if(tab>0&&!filled)Assert.Equal(Visibility.Collapsed,((FrameworkElement)window.FindName(tab==1?"StopDetailPane":"CargoDetailPane")).Visibility);
                    if(filled&&tab==2)
                    {
                        var scroll=(ScrollViewer)window.FindName("CargoDetailScroll");scroll.ScrollToBottom();Layout(root,width,height);
                        var weight=(FrameworkElement)window.FindName("CargoWeight");
                        var pane=(FrameworkElement)window.FindName("CargoDetailPane");
                        Assert.True(weight.ActualWidth>pane.ActualWidth*0.7,"The kg input must use the space freed by the retired volume column.");
                        scroll.ScrollToTop();
                    }
                }
                Assert.Equal(0,requests.Calls); // captures never save/submit
            }
            finally{window.Close();}
        }
    });
    [Fact] public void ApprovedCustomerSummary_UsesRealModelAndDoesNotDirtyOnSelection()=>OnSta(()=>
    {
        var vm=new TransportRequestEditorViewModel(new Requests(),new Customers(),new EditorClock());vm.InitializeAsync().GetAwaiter().GetResult();
        Assert.Null(vm.SelectedCustomer);Assert.False(vm.HasUnsavedChanges);vm.SelectedCustomerId=1;
        Assert.Equal("CUS000001",vm.SelectedCustomer!.CustomerCode);Assert.Equal("fixture@example.invalid",vm.SelectedCustomer.Email);
        Assert.Contains("Đang hoạt động",vm.CustomerStatusText);ApprovedSample(vm);
        Assert.Contains("2 điểm lấy · 1 điểm giao",vm.RequestSummaryText);Assert.Contains("750 kg",vm.RequestSummaryText);Assert.DoesNotContain("m³",vm.RequestSummaryText);
        vm.CargoLots[0].WeightKgText="300";Assert.Contains("800 kg",vm.RequestSummaryText);
        vm.AddPickupCommand.Execute(null);Assert.Contains("3 điểm lấy",vm.RequestSummaryText);vm.RemoveStopCommand.Execute(null);Assert.Contains("2 điểm lấy",vm.RequestSummaryText);
    });
    [Fact] public void ApprovedScrollSelectionAndAddressIssue_KeepFieldReachable()=>OnSta(()=>
    {
        var vm=Editor(new());ApprovedSample(vm);var window=new TransportRequestEditorWindow(vm,confirmDiscard:()=>true);
        try
        {
            var root=(FrameworkElement)window.Content;vm.SelectedTabIndex=1;Layout(root,1000,700);
            var scroll=(ScrollViewer)window.FindName("StopDetailScroll");Assert.Null(window.FindName("StopWindowExpander"));
            Layout(root,1000,560);scroll.ScrollToBottom();Layout(root,1000,560);
            vm.SelectedStop=vm.Stops[1];Layout(root,1000,700);Assert.Equal(0,scroll.VerticalOffset);
            vm.SelectedStop=null;Layout(root,1000,700);Assert.True(vm.ShowStopSelectionPrompt);Assert.Equal(Visibility.Collapsed,((FrameworkElement)window.FindName("StopDetailPane")).Visibility);
            var issue=new RequestValidationIssue("Sai địa chỉ",1,vm.Stops[0],"Address");
            var button=new Button{DataContext=issue};typeof(TransportRequestEditorWindow).GetMethod("ValidationIssue_Click",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(window,[button,new RoutedEventArgs()]);
            Layout(root,1000,700);Assert.Same(vm.Stops[0],vm.SelectedStop);
        }
        finally{window.Close();}
    });
    private static void ApprovedInputState(UIElement item,string keyName,bool value)
    {
        var key=(DependencyPropertyKey)typeof(UIElement).GetField(keyName,BindingFlags.Static|BindingFlags.NonPublic)!.GetValue(null)!;
        item.SetValue(key,value); // synthetic input state only; exercises the actual production template
    }
    [Fact] public void ApprovedSummaryCard_NormalHoverSelectedAndFocus_DoNotResize()=>OnSta(()=>
    {
        var vm=Editor(new());ApprovedSample(vm);vm.SelectedTabIndex=2;var window=new TransportRequestEditorWindow(vm,confirmDiscard:()=>true);
        try
        {
            var root=(FrameworkElement)window.Content;Layout(root,1280,800);var list=(ListBox)window.FindName("CargoSummaryList");
            var item=(ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);var surface=(Border)item.Template.FindName("SummarySurface",item);var size=item.RenderSize;
            Assert.Equal("#FFFFFFFF",surface.Background.ToString());Assert.Equal("#FFCBD5E1",surface.BorderBrush.ToString());Assert.Equal(new Thickness(1),surface.BorderThickness);
            ApprovedInputState(item,"IsMouseOverPropertyKey",true);Layout(root,1280,800);Assert.Equal("#FFF1F5F9",surface.Background.ToString());Assert.Equal(size,item.RenderSize);
            ApprovedInputState(item,"IsMouseOverPropertyKey",false);item.IsSelected=true;Layout(root,1280,800);Assert.Equal("#FFEFF6FF",surface.Background.ToString());Assert.Equal(new Thickness(2),surface.BorderThickness);Assert.Equal(size,item.RenderSize);
            ApprovedInputState(item,"IsKeyboardFocusWithinPropertyKey",true);Layout(root,1280,800);Assert.Equal(Visibility.Visible,((Border)item.Template.FindName("SummaryFocus",item)).Visibility);Assert.Equal(size,item.RenderSize);
            ApprovedInputState(item,"IsKeyboardFocusWithinPropertyKey",false);Assert.Equal("#FFEFF6FF",surface.Background.ToString());
        }
        finally{window.Close();}
    });
    [Fact] public void ApprovedSaveAndSubmitButtons_StillExecuteProductionCommandsAgainstFixture()=>OnSta(()=>
    {
        var requests=new Requests();var vm=Editor(requests);ApprovedSample(vm);var window=new TransportRequestEditorWindow(vm,confirmDiscard:()=>true);
        try
        {
            Layout((FrameworkElement)window.Content,1280,800);
            var saveButton=(Button)window.FindName("SaveDraftButton");
            Assert.NotNull(saveButton.Template.FindName("Surface",saveButton));
            ((Button)window.FindName("SaveDraftButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Assert.True(requests.Calls==1,string.Join(" | ",vm.ValidationMessages)+" / "+vm.StatusMessage);
            ((Button)window.FindName("SubmitRequestButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Assert.Equal(2,requests.Calls);Assert.True(vm.HasUnsavedChanges);
        }
        finally{window.Close();}
    });
}

public sealed partial class TransportRequestEditorValidationTests
{
    [Theory]
    [InlineData(900, 620)] [InlineData(1100, 800)] [InlineData(1150, 800)] [InlineData(1280, 800)] [InlineData(1920, 1080)]
    public void GeneralTabExpandsWithWindowButKeepsDateInputsAndFooterInBounds(int width, int height) => OnSta(() =>
    {
        var vm = Editor(new Requests());
        var window = new TransportRequestEditorWindow(vm, confirmDiscard: () => true);
        try
        {
            var root = (FrameworkElement)window.Content; Layout(root, width, height);
            var columns = (Panel)window.FindName("GeneralColumns");
            Assert.InRange(columns.ActualWidth, Math.Min(width - 100, 1500), width);
            var first = columns.Children[0]; var second = columns.Children[1];
            var firstBounds = first.TransformToAncestor(columns).TransformBounds(new Rect(first.RenderSize));
            var secondBounds = second.TransformToAncestor(columns).TransformBounds(new Rect(second.RenderSize));
            if (columns.ActualWidth >= 1040)
            {
                Assert.True(secondBounds.Left >= firstBounds.Right + 19);
                Assert.Equal(0.4, firstBounds.Width / (firstBounds.Width + secondBounds.Width), 2);
            }
            else Assert.True(secondBounds.Top >= firstBounds.Bottom + 19);
            var times = (Panel)window.FindName("RequestedTimesColumns");
            var pickupBounds = ((FrameworkElement)times.Children[0]).TransformToAncestor(times).TransformBounds(new Rect(times.Children[0].RenderSize));
            var deliveryBounds = ((FrameworkElement)times.Children[1]).TransformToAncestor(times).TransformBounds(new Rect(times.Children[1].RenderSize));
            if (times.ActualWidth >= 620) Assert.True(deliveryBounds.Left >= pickupBounds.Right + 19);
            else Assert.True(deliveryBounds.Top >= pickupBounds.Bottom + 19);
            foreach (var name in new[] { "RequestedPickupInput", "RequestedDeliveryInput" })
            {
                var input = (RequestDateTimePicker)window.FindName(name);
                Assert.True(input.DateAboveTime);
                Assert.InRange(input.ActualWidth, 260, 620);
                var date = (DatePicker)input.FindName("DatePart");
                var hour = (ComboBox)input.FindName("HourPart");
                var minute = (ComboBox)input.FindName("MinutePart");
                var clear = (Button)input.FindName("ClearTimeButton");
                var dateBounds = date.TransformToAncestor(input).TransformBounds(new Rect(date.RenderSize));
                foreach (var part in new FrameworkElement[] { hour, minute, clear })
                {
                    var bounds = part.TransformToAncestor(input).TransformBounds(new Rect(part.RenderSize));
                    Assert.Equal(40, bounds.Height, 1);
                    Assert.True(bounds.Top >= dateBounds.Bottom + 11);
                    Assert.InRange(bounds.Right, 0, input.ActualWidth + 1);
                }
            }
            var summary = (System.Windows.Controls.Primitives.UniformGrid)window.FindName("RequestSummaryColumns");
            Assert.Equal(3, summary.Columns);
            var summaryWidths = summary.Children.Cast<FrameworkElement>().Select(c => c.ActualWidth).ToArray();
            Assert.InRange(summaryWidths.Max() - summaryWidths.Min(), 0, 1);
            foreach (var buttonName in new[] { "SummaryPickupButton", "SummaryDeliveryButton", "SummaryCargoButton" })
            {
                var button = (Button)window.FindName(buttonName);
                var bounds = button.TransformToAncestor(summary).TransformBounds(new Rect(button.RenderSize));
                Assert.InRange(bounds.Right, 0, summary.ActualWidth + 1);
                Assert.InRange(bounds.Bottom, 0, summary.ActualHeight + 1);
            }
            ApprovedBoundsCheck(window, 0);
            Assert.Equal(Visibility.Collapsed, ((Border)window.FindName("ValidationSummaryPanel")).Visibility);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(1, "StopEmptyCard")] [InlineData(2, "CargoEmptyCard")]
    public void EmptyCardsUseAvailableWidthAndSitBelowToolbar(int tab, string cardName) => OnSta(() =>
    {
        var vm = Editor(new Requests()); vm.SelectedTabIndex = tab;
        var window = new TransportRequestEditorWindow(vm, confirmDiscard: () => true);
        try
        {
            var root = (FrameworkElement)window.Content; Layout(root, 1280, 800);
            var card = (Border)window.FindName(cardName);
            Assert.Equal(Visibility.Visible, card.Visibility); Assert.Equal(VerticalAlignment.Top, card.VerticalAlignment);
            Assert.True(card.ActualWidth > 1100); Assert.InRange(card.ActualHeight, 70, 180);
            var parent = (FrameworkElement)card.Parent;
            Assert.InRange(card.TranslatePoint(new Point(), parent).Y, 0, 1);
            ApprovedBoundsCheck(window, tab);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void MissingSubmissionRequirementsAreGroupedAndDisappearAsRowsAreAdded() => OnSta(() =>
    {
        var requests = new Requests(); var vm = Editor(requests);
        var window = new TransportRequestEditorWindow(vm, confirmDiscard: () => true);
        try
        {
            var root = (FrameworkElement)window.Content; Layout(root, 1280, 800);
            Assert.False(vm.HasValidationIssues);
            vm.SubmitCommand.Execute(null); Layout(root, 1280, 800);
            Assert.Equal(0, requests.Calls); Assert.Equal(3, vm.ValidationIssues.Count);
            Assert.Equal(2, vm.ValidationGroups.Count);
            var panel = (Border)window.FindName("ValidationSummaryPanel");
            Assert.Equal(Visibility.Visible, panel.Visibility); Assert.InRange(panel.ActualHeight, 60, 150);
            Assert.False(((Expander)window.FindName("ValidationDetails")).IsExpanded);
            var groups = (ItemsControl)window.FindName("ValidationGroupLinks");
            var links = Visuals<Button>(groups).Where(b => b.DataContext is RequestValidationGroup).ToArray();
            Assert.Equal(2, links.Length);
            links[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Assert.Equal(2, vm.SelectedTabIndex);
            links[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Assert.Equal(1, vm.SelectedTabIndex);
            vm.AddPickupCommand.Execute(null);
            Assert.Equal(2, vm.ValidationIssues.Count); Assert.Equal(1, vm.PickupCount);
            vm.AddDeliveryCommand.Execute(null);
            Assert.Single(vm.ValidationIssues); Assert.Equal(1, vm.DeliveryCount);
            vm.AddCargoCommand.Execute(null); Layout(root, 1280, 800);
            Assert.Empty(vm.ValidationIssues); Assert.False(vm.HasValidationIssues);
            Assert.Equal(Visibility.Collapsed, panel.Visibility); Assert.Equal(0, requests.Calls);
            // Adding rows resolves only the missing-row messages, not the fields required for submission.
            vm.SubmitCommand.Execute(null); Assert.True(vm.HasValidationIssues); Assert.Equal(0, requests.Calls);
            ApprovedBoundsCheck(window, vm.SelectedTabIndex);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void SummaryLinksNavigateWithoutAddingRowsAndCargoUnitRemainsFreeText() => OnSta(() =>
    {
        var requests = new Requests(); var vm = Editor(requests);
        var window = new TransportRequestEditorWindow(vm, confirmDiscard: () => true);
        try
        {
            var root = (FrameworkElement)window.Content; Layout(root, 1280, 800);
            ((Button)window.FindName("SummaryPickupButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1, vm.SelectedTabIndex); Assert.Empty(vm.Stops);
            vm.SelectedTabIndex = 0; Layout(root, 1280, 800);
            ((Button)window.FindName("SummaryDeliveryButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1, vm.SelectedTabIndex); Assert.Empty(vm.Stops);
            vm.SelectedTabIndex = 0; Layout(root, 1280, 800);
            ((Button)window.FindName("SummaryCargoButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(2, vm.SelectedTabIndex); Assert.Empty(vm.CargoLots);
            vm.AddCargoCommand.Execute(null); Layout(root, 1280, 800);
            var input = Assert.IsType<TextBox>(window.FindName("CargoUnit"));
            input.Text = "Pallet đặc biệt"; input.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
            Assert.Equal("Pallet đặc biệt", vm.SelectedLot!.Unit); Assert.Equal(0, requests.Calls);
            vm.AddPickupCommand.Execute(null); vm.AddDeliveryCommand.Execute(null);
            vm.SelectedTabIndex = 0; Layout(root, 1280, 800);
            foreach (var name in new[] { "SummaryPickupCount", "SummaryDeliveryCount", "SummaryCargoCount" })
                Assert.Equal("1", ((TextBlock)window.FindName(name)).Text);
            Assert.Equal("Xem điểm lấy", ((Button)window.FindName("SummaryPickupButton")).Content);
            Assert.Equal("Xem điểm giao", ((Button)window.FindName("SummaryDeliveryButton")).Content);
            Assert.Equal("Xem lô hàng", ((Button)window.FindName("SummaryCargoButton")).Content);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void StackedDateTimeLayoutKeepsBindingsPartialInputAndClearBehavior() => OnSta(() =>
    {
        var vm = Editor(new Requests());
        var window = new TransportRequestEditorWindow(vm, confirmDiscard: () => true);
        try
        {
            var root = (FrameworkElement)window.Content; Layout(root, 1280, 800);
            var picker = (RequestDateTimePicker)window.FindName("RequestedPickupInput");
            picker.Clock = new EditorClock();
            var date = (DatePicker)picker.FindName("DatePart");
            var hour = (ComboBox)picker.FindName("HourPart");
            var minute = (ComboBox)picker.FindName("MinutePart");
            hour.SelectedItem = "22"; Assert.Contains("[chưa chọn ngày]", vm.RequestedPickupText);
            date.SelectedDate = new DateTime(2026, 10, 20); minute.SelectedItem = "01";
            Assert.Equal("2026-10-20 22:01", vm.RequestedPickupText);
            vm.RequestedDeliveryText = "2026-10-21 09:30";
            var delivery = (RequestDateTimePicker)window.FindName("RequestedDeliveryInput");
            Assert.Equal("09", ((ComboBox)delivery.FindName("HourPart")).SelectedItem);
            ((Button)picker.FindName("ClearTimeButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Empty(vm.RequestedPickupText); Assert.Null(date.SelectedDate);
            Assert.Equal(-1, hour.SelectedIndex); Assert.Equal(-1, minute.SelectedIndex);
            // Layout changes must not erase invalid imported dates or their editable raw input.
            picker.AllowRawText = true; picker.Text = "ngày nhập chưa hợp lệ";
            Assert.Equal(Visibility.Visible, ((FrameworkElement)picker.FindName("RawTextPanel")).Visibility);
            picker.DateAboveTime = false; picker.DateAboveTime = true;
            Assert.Equal("ngày nhập chưa hợp lệ", picker.Text);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("", false)] [InlineData("   ", false)] [InlineData("A", false)]
    [InlineData(" A ", false)] [InlineData("1", false)] [InlineData("123", false)]
    [InlineData("--", false)] [InlineData("a\u0301", false)]
    [InlineData("An", true)] [InlineData(" Bảo ", true)] [InlineData("Tổ 1", true)]
    [InlineData("A1", true)] [InlineData("a\u0301n", true)]
    public void ContactNameChecksTrimmedLengthAndLettersOnBlurAndBeforeSave(string text, bool valid) => OnSta(() =>
    {
        var api = new Requests { CreateResponse = input => Task.FromResult(Reply(input)) };
        var vm = Editor(api); Fill(vm); var row = vm.Stops[0]; row.ContactName = text;
        vm.ValidateField(row, nameof(row.ContactName));
        Assert.Equal(!valid, row.GetErrors(nameof(row.ContactName)).Cast<string>().Any());
        // Save rebuilds validation, so it must also reject input when no blur event happened.
        vm.SaveCommand.Execute(null);
        Assert.Equal(valid ? 1 : 0, api.Calls);
        if (!valid)
        {
            Assert.Contains(vm.ValidationIssues, i => ReferenceEquals(i.Row, row) && i.Field == nameof(row.ContactName));
            row.ContactName = "Người liên hệ"; vm.ValidateField(row, nameof(row.ContactName));
            Assert.Empty(row.GetErrors(nameof(row.ContactName)).Cast<string>());
        }
    });

    [Theory]
    [InlineData("", false)] [InlineData("  ", false)] [InlineData("A", false)]
    [InlineData(" A ", false)] [InlineData("a\u0301", false)]
    [InlineData("Gạo", true)] [InlineData("  3M  ", true)] [InlineData("12", false)]
    [InlineData("123", false)] [InlineData("000", false)] [InlineData("--", false)]
    [InlineData("١٢٣", false)] [InlineData("Gạo ST25", true)] [InlineData("ST25", true)]
    public void CargoNameRequiresTwoCharactersAndLettersOnBlurAndBeforeSave(string text, bool valid) => OnSta(() =>
    {
        var api = new Requests { CreateResponse = input => Task.FromResult(Reply(input)) };
        var vm = Editor(api); Fill(vm); var row = vm.CargoLots[0]; row.CargoName = text;
        vm.ValidateField(row, nameof(row.CargoName));
        Assert.Equal(!valid, row.GetErrors(nameof(row.CargoName)).Cast<string>().Any());
        vm.SaveCommand.Execute(null);
        Assert.Equal(valid ? 1 : 0, api.Calls);
        if (!valid) Assert.Contains(vm.ValidationIssues, i => ReferenceEquals(i.Row, row) && i.Field == nameof(row.CargoName));
    });

    [Fact]
    public void InvalidNamesBlockSubmissionEvenWithoutLeavingTheirFields() => OnSta(() =>
    {
        var api = new Requests(); var vm = Editor(api); Fill(vm);
        vm.Stops[0].ContactName = "12"; vm.CargoLots[0].CargoName = "123";
        vm.SubmitCommand.Execute(null);
        Assert.Equal(0, api.Calls);
        Assert.Contains(vm.ValidationIssues, i => i.Row == vm.Stops[0] && i.Field == "ContactName");
        Assert.Contains(vm.ValidationIssues, i => i.Row == vm.CargoLots[0] && i.Field == "CargoName");
    });

    [Fact]
    public void ImportedNamesUseTheSameRulesAndErrorsClearWhenCorrected() => OnSta(() =>
    {
        var input = ExcelInput(); input.Stops[0].ContactName = "123"; input.CargoLots[0].CargoName = "123";
        var api = new Requests(); var vm = ExcelEditor(input, api);
        Assert.Contains(vm.ValidationIssues, i => i.FromImport && i.Row == vm.Stops[0] && i.Field == "ContactName");
        Assert.Contains(vm.ValidationIssues, i => i.FromImport && i.Row == vm.CargoLots[0] && i.Field == "CargoName");
        vm.Stops[0].ContactName = "Người lấy"; vm.CargoLots[0].CargoName = "Gạo";
        Assert.DoesNotContain(vm.ValidationIssues, i => i.Field is "ContactName" or "CargoName");
        Assert.Equal(0, api.Calls);
    });

    [Fact]
    public void NumericCargoNameDisplaysInlineErrorOnBlurAndClearsAfterCorrection() => OnSta(() =>
    {
        var api = new Requests(); var vm = Editor(api); Fill(vm);
        vm.SelectedLot = vm.CargoLots[0]; vm.SelectedTabIndex = 2;
        var window = new TransportRequestEditorWindow(vm, confirmDiscard: () => true);
        try
        {
            var root = (FrameworkElement)window.Content; Layout(root, 1280, 800);
            var input = (TextBox)window.FindName("CargoNameInput"); input.Text = "123";
            input.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
            input.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent)); Layout(root, 1280, 800);
            Assert.True(Validation.GetHasError(input));
            const string message = "Tên hàng phải có ít nhất 2 ký tự và chứa chữ cái.";
            Assert.Contains(Visuals<TextBlock>((FrameworkElement)window.FindName("CargoDetailPane")), t => t.Text == message);
            input.Text = "Gạo ST25"; input.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
            input.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent)); Layout(root, 1280, 800);
            Assert.False(Validation.GetHasError(input));
            Assert.DoesNotContain(Visuals<TextBlock>((FrameworkElement)window.FindName("CargoDetailPane")), t => t.Text == message);
            Assert.Equal("Gạo ST25", vm.SelectedLot!.CargoName); Assert.Equal(0, api.Calls);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void ClickingLastDetailKeepsScrolledErrorsClippedBelowTheExpanderHeader() => OnSta(() =>
    {
        var api = new Requests(); var vm = Editor(api); vm.RequestedPickupText = "[chưa chọn ngày] 22:--";
        vm.SubmitCommand.Execute(null);
        var window = new TransportRequestEditorWindow(vm, confirmDiscard: () => true);
        try
        {
            var root = (FrameworkElement)window.Content; Layout(root, 900, 620);
            var details = (Expander)window.FindName("ValidationDetails"); details.IsExpanded = true;
            Layout(root, 900, 620);
            var scroll = (ScrollViewer)window.FindName("ValidationDetailsScroll");
            Assert.True(scroll.ClipToBounds); Assert.True(scroll.ScrollableHeight > 0);
            var before = scroll.TransformToAncestor(details).TransformBounds(new Rect(scroll.RenderSize));
            var cargoLink = Visuals<Button>(scroll).Single(b => b.DataContext is RequestValidationIssue { TabIndex: 2 });
            scroll.ScrollToBottom(); Layout(root, 900, 620);
            cargoLink.Focus(); cargoLink.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(root, 900, 620);
            Assert.Equal(2, vm.SelectedTabIndex); Assert.True(details.IsExpanded);
            var after = scroll.TransformToAncestor(details).TransformBounds(new Rect(scroll.RenderSize));
            Assert.Equal(before.Top, after.Top, 1); Assert.True(after.Top >= 20);
            Assert.True(scroll.ClipToBounds); Assert.InRange(scroll.ActualHeight, 1, 110);
            Assert.Equal(0, api.Calls); ApprovedBoundsCheck(window, 2);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("CargoPickup", "PICKUP")] [InlineData("CargoDelivery", "DELIVERY")]
    public void CargoStopDropdownShowsLabelsAndRetainsKeysWhenLabelsChange(string inputName, string kind) => OnSta(() =>
    {
        var api = new Requests(); var vm = Editor(api); Fill(vm);
        vm.SelectedLot = vm.CargoLots[0]; vm.SelectedTabIndex = 2;
        var window = new TransportRequestEditorWindow(vm, confirmDiscard: () => true)
            { Width = 1280, Height = 800, Opacity = 0, ShowInTaskbar = false, ShowActivated = false };
        try
        {
            window.Show(); var root = (FrameworkElement)window.Content; Layout(root, 1280, 800);
            var combo = (ComboBox)window.FindName(inputName);
            var stop = vm.Stops.Single(s => s.StopType == kind);
            Assert.Same(stop, combo.SelectedItem); Assert.Equal(stop.ClientKey, combo.SelectedValue);
            Assert.Contains(Visuals<TextBlock>(combo), text => text.Text == stop.DisplayLabel);
            Assert.DoesNotContain(Visuals<TextBlock>(combo), text => text.Text.Contains("Logistics.Admin.Wpf.ViewModels"));
            stop.ContactName = "Liên hệ mới"; stop.Address = "Địa chỉ đã cập nhật";
            Layout(root, 1280, 800);
            Assert.Contains(Visuals<TextBlock>(combo), text => text.Text == stop.DisplayLabel);
            Assert.Equal(stop.ClientKey, combo.SelectedValue);
            var popup = (System.Windows.Controls.Primitives.Popup)combo.Template.FindName("PART_Popup", combo);
            ((UIElement)popup.Child).Opacity = 0; // Keep the synthetic popup invisible.
            combo.IsDropDownOpen = true; Layout(root, 1280, 800);
            var item = Assert.IsType<ComboBoxItem>(combo.ItemContainerGenerator.ContainerFromItem(stop));
            item.ApplyTemplate(); item.UpdateLayout();
            Assert.Contains(Visuals<TextBlock>(item), text => text.Text == stop.DisplayLabel);
            Assert.DoesNotContain(Visuals<TextBlock>(item), text => text.Text.Contains("Logistics.Admin.Wpf.ViewModels"));
            combo.IsDropDownOpen = false;
            Assert.Equal(stop.ClientKey, kind == "PICKUP" ? vm.SelectedLot!.PickupStopKey : vm.SelectedLot!.DeliveryStopKey);
            Assert.Equal(0, api.Calls);
        }
        finally { window.Close(); }
    });
}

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
