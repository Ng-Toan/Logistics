using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Requests;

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
            var root=(FrameworkElement)window.Content;ApprovedSnapshot(root,"clear-cargo-selection-1000x700",(int)root.ActualWidth,(int)root.ActualHeight);
            window.Width=1280;window.Height=800;vm.SelectedTabIndex=1;window.UpdateLayout();var stop=(Button)window.FindName("ClearStopSelectionButton");Assert.True(stop.IsEnabled);stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle,new Action(()=>{}));Assert.Null(vm.SelectedStop);Assert.False(stop.IsEnabled);Assert.Equal(stops,vm.Stops);Assert.Equal(0,requests.Calls);
            ApprovedSnapshot(root,"clear-stop-selection-1280x800",(int)root.ActualWidth,(int)root.ActualHeight);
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
    private static void ApprovedSnapshot(FrameworkElement root,string name,int width,int height)
    {
        var dir=Environment.GetEnvironmentVariable("LOGISTICS_APPROVED_LAYOUT_RENDER_DIR");if(string.IsNullOrWhiteSpace(dir))return;
        System.IO.Directory.CreateDirectory(dir);
        var bitmap=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
        var bg=new DrawingVisual();using(var dc=bg.RenderOpen())dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(245,247,251)),null,new Rect(0,0,width,height));
        bitmap.Render(bg);bitmap.Render(root);var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bitmap));
        using var file=System.IO.File.Create(System.IO.Path.Combine(dir,name+".png"));png.Save(file);
    }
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
                    ApprovedSnapshot(root,$"production-offscreen-{(filled?"filled":"empty")}-tab{tab+1}-{width}x{height}",width,height);
                    if(filled&&tab==2)
                    {
                        var scroll=(ScrollViewer)window.FindName("CargoDetailScroll");scroll.ScrollToBottom();Layout(root,width,height);
                        var weight=(FrameworkElement)window.FindName("CargoWeight");
                        var pane=(FrameworkElement)window.FindName("CargoDetailPane");
                        Assert.True(weight.ActualWidth>pane.ActualWidth*0.7,"The kg input must use the space freed by the retired volume column.");
                        ApprovedSnapshot(root,$"production-offscreen-weight-{width}x{height}",width,height);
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
            ApprovedInputState(item,"IsMouseOverPropertyKey",true);Layout(root,1280,800);Assert.Equal("#FFF1F5F9",surface.Background.ToString());Assert.Equal(size,item.RenderSize);ApprovedSnapshot(root,"production-card-hover-synthetic-1280x800",1280,800);
            ApprovedInputState(item,"IsMouseOverPropertyKey",false);item.IsSelected=true;Layout(root,1280,800);Assert.Equal("#FFEFF6FF",surface.Background.ToString());Assert.Equal(new Thickness(2),surface.BorderThickness);Assert.Equal(size,item.RenderSize);
            ApprovedInputState(item,"IsKeyboardFocusWithinPropertyKey",true);Layout(root,1280,800);Assert.Equal(Visibility.Visible,((Border)item.Template.FindName("SummaryFocus",item)).Visibility);Assert.Equal(size,item.RenderSize);ApprovedSnapshot(root,"production-card-focus-synthetic-1280x800",1280,800);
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
    [Fact] public void ApprovedEditor_OptInRealWindowCapturesWithFixtureClients()=>OnSta(()=>
    {
        if(Environment.GetEnvironmentVariable("LOGISTICS_APPROVED_LAYOUT_LIVE")!="1")return;
        var records=new List<object>();
        foreach(var size in new[]{(1280,800),(1000,700),(0,0)})
        foreach(var filled in new[]{false,true})
        {
            var requests=new Requests();var vm=new TransportRequestEditorViewModel(requests,new Customers(),new EditorClock());
            vm.InitializeAsync().GetAwaiter().GetResult();if(filled){vm.SelectedCustomerId=1;ApprovedSample(vm);}
            var window=new TransportRequestEditorWindow(vm,confirmDiscard:()=>true){Width=size.Item1==0?1280:size.Item1,Height=size.Item2==0?800:size.Item2,ShowInTaskbar=false};
            try
            {
                window.Show();if(size.Item1==0)window.WindowState=WindowState.Maximized;
                for(var tab=0;tab<3;tab++)
                {
                    vm.SelectedTabIndex=tab;window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle,new Action(()=>{}));window.UpdateLayout();
                    var root=(FrameworkElement)window.Content;var width=(int)Math.Ceiling(root.ActualWidth);var height=(int)Math.Ceiling(root.ActualHeight);
                    var bounds=ApprovedBoundsCheck(window,tab);
                    ApprovedSnapshot(root,$"production-live-{(size.Item1==0?"max":size.Item1+"x"+size.Item2)}-{(filled?"filled":"empty")}-tab{tab+1}-{width}x{height}",width,height);
                    records.Add(new{State=window.WindowState.ToString(),WindowWidth=window.ActualWidth,WindowHeight=window.ActualHeight,Dpi=VisualTreeHelper.GetDpi(window).DpiScaleX,Tab=tab,Filled=filled,Bounds=bounds});
                    if(filled&&tab==2&&size.Item1==1280)
                    {
                        var list=(ListBox)window.FindName("CargoSummaryList");
                        var item=(ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(vm.SelectedLot);
                        Keyboard.Focus(item);window.UpdateLayout();Assert.True(item.IsKeyboardFocusWithin);
                        ApprovedSnapshot(root,"production-live-card-keyboard-focus-1280x800",width,height);
                        ((TextBox)window.FindName("CargoNameInput")).Focus();window.UpdateLayout();
                        Assert.False(item.IsKeyboardFocusWithin);Assert.True(item.IsSelected);
                        Assert.Equal("#FFEFF6FF",((Border)item.Template.FindName("SummarySurface",item)).Background.ToString());
                        ApprovedSnapshot(root,"production-live-card-selected-inactive-1280x800",width,height);
                    }
                }
                Assert.Equal(0,requests.Calls);
            }
            finally{window.Close();}
        }
        var dir=Environment.GetEnvironmentVariable("LOGISTICS_APPROVED_LAYOUT_RENDER_DIR");if(!string.IsNullOrWhiteSpace(dir))System.IO.File.WriteAllText(System.IO.Path.Combine(dir,"production-live-bounds.json"),JsonSerializer.Serialize(records,new JsonSerializerOptions{WriteIndented=true}));
    });
}
