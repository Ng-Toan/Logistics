using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Quotes;
using Logistics.Contracts.Quotations;
using static Logistics.Admin.Wpf.Tests.RedeliveryWorkflowTests;

namespace Logistics.Admin.Wpf.Tests;

public sealed class QuotationFeeDescriptionTests
{
    private sealed class Client:IQuotationApiClient
    {
        public Func<QuotationDraftInput,Task<QuotationDetailResponse>>? Write;
        public QuotationRouteBasis Route = FixtureRoute;
        public int Writes;
        public Task<IReadOnlyList<RoutePricingVehicle>> GetPricingVehiclesAsync()=>Task.FromResult<IReadOnlyList<RoutePricingVehicle>>([new(1,"Fixture van",900)]);
        public Task<QuotationRoutePreview> PreviewRoutePriceAsync(long requestId,long vehicleTypeId)=>Task.FromResult(new QuotationRoutePreview(Route,"fixture-receipt"));
        public Task<QuotationPageResponse> GetPageAsync(QuotationListQuery q)=>throw new NotSupportedException();
        public Task<QuotationDetailResponse> GetByIdAsync(long id)=>throw new NotSupportedException();
        public Task<QuotationDetailResponse> CreateAsync(CreateQuotationDraftRequest input){Writes++;return Write?.Invoke(input)??throw new NotSupportedException();}
        public Task<QuotationDetailResponse> UpdateAsync(long id,UpdateQuotationDraftRequest input){Writes++;return Write?.Invoke(input)??throw new NotSupportedException();}
        public Task<QuotationEligibleRequestPage> GetEligibleRequestsAsync(string? search,int page)=>throw new NotSupportedException();
    }
    private static IEnumerable<T> Visuals<T>(DependencyObject root) where T:DependencyObject
    {
        for(var i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
        {
            var child=VisualTreeHelper.GetChild(root,i);if(child is T value)yield return value;
            foreach(var nested in Visuals<T>(child))yield return nested;
        }
    }
    private static readonly QuotationRouteBasis FixtureRoute=new(1,1,"Fixture van",1,100,0,0,[]);
    private static QuotationDetailResponse SavedDraft(QuotationDraftInput input)=>new(
        new(99,"QUO-TEST",7,"REQ-TEST","Khách mẫu",1,"Draft",100,0,100,
            new DateTimeOffset(2030,1,8,0,0,0,TimeSpan.Zero),null,1),null,null,"test@example.invalid","0901234567",true,true,
        new DateTimeOffset(2030,1,1,0,0,0,TimeSpan.Zero),DateTimeOffset.MinValue,
        input.Items.Select((line,i)=>new QuotationChargeResponse(i+1,input.UseRoutePricing?"TripFare":"Adjustment",line.Description,line.Quantity!.Value,line.UnitPrice!.Value,100,i+1)).ToArray(),null) { Route=input.UseRoutePricing?FixtureRoute:null };

    [Fact]
    public void InitialPricingLoadAndCalculateButtonUseTheGeneratedReadOnlyLines()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new Client();
        var vm=new QuotationEditorViewModel(api){SelectedRequest=new(7,"REQ-TEST","Khách mẫu","test@example.invalid","0901234567")};
        var window=new QuotationEditorWindow(vm){Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            window.Show();await Idle();vm.SelectedVehicle=Assert.Single(vm.PricingVehicles);
            Assert.False(vm.CanSave);
            var calculate=Visuals<Button>(window).Single(b=>Equals(b.Content,"Tính cước"));
            Assert.True(calculate.IsEnabled);calculate.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));await Idle();
            Assert.Equal("Cước chuyến",Assert.Single(vm.Lines).Description);
            Assert.True(((DataGrid)window.FindName("LinesGrid")).IsReadOnly);
            Assert.True(vm.CanSave);Assert.False(vm.CanEditFeeLines);
            AssertFooterAtWindowBottom(window);
        }
        finally{window.Close();}
    });

    [Fact]
    public void CalculatingRouteKeepsAllGeneratedFeesInTheOuterScroll() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var api = new Client
        {
            Route = FixtureRoute with
            {
                ExtraStops = 1,
                ExtraStopVnd = 30,
                Handling = new(1, null,
                    [new(4, 1, "Pickup", "Địa chỉ lấy hàng kiểm thử", "COMPANY", 100, 0, 500, 40)])
            }
        };
        var vm = new QuotationEditorViewModel(api)
        {
            SelectedRequest = new(7, "REQ-TEST", "Khách mẫu", "test@example.invalid", "0901234567")
        };
        var window = new QuotationEditorWindow(vm) { Width = 760, Opacity = 0, ShowInTaskbar = false, ShowActivated = false };
        try
        {
            window.Show();
            await Idle();
            vm.SelectedVehicle = Assert.Single(vm.PricingVehicles);
            var calculate = Visuals<Button>(window).Single(button => Equals(button.Content, "Tính cước"));
            calculate.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            await Idle();
            window.UpdateLayout();

            Assert.Equal(3, vm.Lines.Count);
            AssertCompactFeeTable(window, 3);
            AssertFooterAtWindowBottom(window);
        }
        finally { window.Close(); }
    });
    [Theory][InlineData(760,540)][InlineData(1000,700)][InlineData(1280,800)][InlineData(1920,1080)]
    public void SavingShortDraftKeepsFooterNextToChargesWithoutAStretchedGap(int width,int height)=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new Client{Write=input=>Task.FromResult(SavedDraft(input))};
        var vm=new QuotationEditorViewModel(api){SelectedRequest=new(7,"REQ-TEST","Khách mẫu","test@example.invalid","0901234567")};
        vm.Lines.Add(new QuotationEditorLine{Description="Phí vận chuyển",Quantity="1",UnitPrice="100"});
        var window=new QuotationEditorWindow(vm){Width=width,Height=height,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            window.Show();await Idle();window.UpdateLayout();
            vm.SelectedVehicle=vm.PricingVehicles.Single();await vm.PreviewRouteAsync();window.UpdateLayout();
            var originalSize=window.RenderSize;
            var scroll=(ScrollViewer)window.FindName("EditorScroll");scroll.ScrollToBottom();await Idle();
            await vm.SaveAsync();Assert.True(vm.Saved);Assert.False(vm.IsNew);Assert.Equal(1,api.Writes);
            await Idle();scroll.ScrollToBottom();await Idle();window.UpdateLayout();
            var requestPanel=(FrameworkElement)window.FindName("RequestSelectionPanel");
            var defaultValidity=(CheckBox)window.FindName("DefaultValidityCheckBox");
            Assert.Equal(Visibility.Visible,requestPanel.Visibility);Assert.False(requestPanel.IsEnabled);
            Assert.Equal(Visibility.Visible,defaultValidity.Visibility);Assert.False(defaultValidity.IsEnabled);
            var root=(FrameworkElement)window.Content;
            var card=(FrameworkElement)window.FindName("ChargesCard");var footer=(FrameworkElement)window.FindName("EditorFooter");
            var cardBottom=card.TranslatePoint(new Point(0,card.ActualHeight),root).Y;
            var footerTop=footer.TranslatePoint(new Point(),root).Y;
            Assert.True(footerTop-cardBottom is >=0 and <=26,
                $"Gap={footerTop-cardBottom}; viewport={scroll.ViewportHeight}; extent={scroll.ExtentHeight}; offset={scroll.VerticalOffset}; layoutDesired={((FrameworkElement)scroll.Content).DesiredSize}; layoutActual={((FrameworkElement)scroll.Content).ActualHeight}; cardDesired={card.DesiredSize}; cardActual={card.ActualHeight}");
            foreach(var name in new[]{"SaveButton","CancelButton"})
            {
                var button=(FrameworkElement)window.FindName(name);
                var bounds=button.TransformToAncestor(root).TransformBounds(new Rect(button.RenderSize));
                Assert.True(bounds.Top>=footerTop);Assert.InRange(bounds.Bottom,0,root.ActualHeight+1);Assert.True(button.IsEnabled);
            }
            Assert.InRange(window.ActualHeight,window.MinHeight,SystemParameters.WorkArea.Height-23);
            AssertFooterAtWindowBottom(window);
            Assert.Equal(originalSize,window.RenderSize);Assert.Equal(SizeToContent.Manual,window.SizeToContent);
            AssertCompactFeeTable(window,vm.Lines.Count);
            Assert.Equal("Cước chuyến",Assert.Single(vm.Lines).Description);
        }
        finally{window.Close();}
    });
    [Fact]public void FailedSaveKeepsWindowBoundsAndEnteredFeeLine()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var input=new CreateQuotationDraftRequest{Items=[new QuotationChargeInput{Description="Phí vận chuyển",Quantity=1,UnitPrice=100}]};
        var api=new Client{Write=_=>throw new AuthenticationApiException("Không kết nối được máy chủ.")};
        var vm=new QuotationEditorViewModel(api,SavedDraft(input));
        var window=new QuotationEditorWindow(vm){Width=1120,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            window.Show();await Idle();window.UpdateLayout();
            var bounds=window.RestoreBounds;var size=window.RenderSize;
            Click(window,"SaveButton");await Idle();window.UpdateLayout();
            Assert.Equal(1,api.Writes);Assert.False(vm.Saved);
            Assert.Equal(bounds,window.RestoreBounds);Assert.Equal(size,window.RenderSize);
            Assert.Equal("Phí vận chuyển",Assert.Single(vm.Lines).Description);
            AssertFooterAtWindowBottom(window);AssertCompactFeeTable(window,1);
        }
        finally{window.Close();}
    });
    [Theory][InlineData(false,1)][InlineData(false,20)][InlineData(true,1)][InlineData(true,20)]
    public void SavingPreservesWindowSizeAndStateAndKeepsAllRowsInTheOuterScroll(bool maximized,int lineCount)=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var api=new Client{Write=input=>Task.FromResult(SavedDraft(input))};
        var legacy=new CreateQuotationDraftRequest { RequestId=7, Items=Enumerable.Range(1,lineCount).Select(i=>new QuotationChargeInput
            {ClientKey=Guid.NewGuid(),SequenceNumber=i,ChargeType="ADJUSTMENT",Description=$"Phí vận chuyển {i}",Quantity=1,UnitPrice=100}).ToList() };
        var vm=new QuotationEditorViewModel(api,SavedDraft(legacy));
        var window=new QuotationEditorWindow(vm){Width=1200,Height=900,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            window.Show();await Idle();
            if(maximized)window.WindowState=WindowState.Maximized;
            await Idle();window.UpdateLayout();
            var originalState=window.WindowState;var originalSize=window.RenderSize;
            var originalBounds=window.RestoreBounds;
            var save=(System.Windows.Controls.Button)window.FindName("SaveButton");
            // Historical manual quotes retain their long fee tables across repeated edits. New quotes use the pricing fixture above.
            for(var attempt=1;attempt<=2;attempt++)
            {
                save.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await Idle();window.UpdateLayout();
                Assert.True(vm.Saved);Assert.Equal(attempt,api.Writes);Assert.Equal(originalState,window.WindowState);
                Assert.Equal(SizeToContent.Manual,window.SizeToContent);
                Assert.Equal(originalSize,window.RenderSize);Assert.Equal(originalBounds,window.RestoreBounds);
            }
            var scroll=(ScrollViewer)window.FindName("EditorScroll");scroll.ScrollToBottom();await Idle();window.UpdateLayout();
            var root=(FrameworkElement)window.Content;
            var footer=(FrameworkElement)window.FindName("EditorFooter");var card=(FrameworkElement)window.FindName("ChargesCard");
            if(!maximized)Assert.InRange(footer.TranslatePoint(new Point(),root).Y-card.TranslatePoint(new Point(0,card.ActualHeight),root).Y,0,26);
            AssertFooterAtWindowBottom(window);
            AssertCompactFeeTable(window,lineCount);
            var table=(DataGrid)window.FindName("LinesGrid");
            if(lineCount>1)
            {
                Assert.True(scroll.ScrollableHeight > 0);
                var lastRow = Assert.IsType<DataGridRow>(table.ItemContainerGenerator.ContainerFromIndex(lineCount - 1));
                Assert.InRange(lastRow.TranslatePoint(new Point(0, lastRow.ActualHeight), root).Y, 0,
                    footer.TranslatePoint(new Point(), root).Y);
                scroll.ScrollToTop();
                await Idle();
                var feeInput = Visuals<TextBox>(table).First();
                var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                {
                    RoutedEvent = Mouse.PreviewMouseWheelEvent
                };
                feeInput.RaiseEvent(wheel);
                await Idle();
                Assert.True(wheel.Handled);
                Assert.True(scroll.VerticalOffset > 0);
            }
            Assert.Equal(lineCount,vm.Lines.Count);
            Assert.True(save.TranslatePoint(new Point(0,save.ActualHeight),root).Y<=root.ActualHeight+1);
            if(!maximized)
            {
                foreach(var size in new[]{new Size(760,540),new Size(1280,800)})
                {
                    window.Width=size.Width;window.Height=size.Height;
                    await Idle();scroll.ScrollToBottom();await Idle();window.UpdateLayout();
                    AssertCompactFeeTable(window,lineCount);
                    AssertFooterAtWindowBottom(window);
                    Assert.True(save.TranslatePoint(new Point(0,save.ActualHeight),root).Y<=root.ActualHeight+1);
                }
            }
        }
        finally{window.Close();}
    });
    private static void AssertCompactFeeTable(QuotationEditorWindow window,int lineCount)
    {
        var card=(FrameworkElement)window.FindName("ChargesCard");
        var table=(DataGrid)window.FindName("LinesGrid");
        Assert.InRange(card.ActualHeight-table.TranslatePoint(new Point(0,table.ActualHeight),card).Y,0,2);
        Assert.True(double.IsPositiveInfinity(table.MaxHeight));
        var innerScroll = Visuals<ScrollViewer>(table).First();
        Assert.Equal(ScrollBarVisibility.Disabled, innerScroll.VerticalScrollBarVisibility);
        Assert.Equal(0, innerScroll.VerticalOffset);
        Assert.InRange(innerScroll.ScrollableHeight, 0, 1);
        var lastRow = Assert.IsType<DataGridRow>(table.ItemContainerGenerator.ContainerFromIndex(lineCount - 1));
        if (lineCount > 1)
        {
            var firstRow = Assert.IsType<DataGridRow>(table.ItemContainerGenerator.ContainerFromIndex(0));
            var rowsHeight = lastRow.TranslatePoint(new Point(0, lastRow.ActualHeight), table).Y
                - firstRow.TranslatePoint(new Point(), table).Y;
            Assert.True(rowsHeight >= lineCount * table.MinRowHeight - 1);
        }
        // Only the horizontal scrollbar may follow the last row.
        Assert.InRange(table.ActualHeight - lastRow.TranslatePoint(new Point(0, lastRow.ActualHeight), table).Y, -0.01, 24);
    }
    private static void AssertFooterAtWindowBottom(QuotationEditorWindow window)
    {
        var root=(FrameworkElement)window.Content;
        var footer=(FrameworkElement)window.FindName("EditorFooter");
        Assert.InRange(root.ActualHeight-footer.TranslatePoint(new Point(0,footer.ActualHeight),root).Y,-0.01,1);
    }
    private static void Click(QuotationEditorWindow window,string name)
    {
        var button=(Button)window.FindName(name);
        button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
    }
    [Theory][InlineData(false)][InlineData(true)]
    public void AddingAndRemovingFeeRowsFitsWindowUpToScreenLimitWithoutResizingOnSave(bool maximized)=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var input=new CreateQuotationDraftRequest
        {
            Items=[new QuotationChargeInput{Description="Phí vận chuyển",Quantity=1,UnitPrice=100}]
        };
        var api=new Client{Write=value=>Task.FromResult(SavedDraft(value))};
        var vm=new QuotationEditorViewModel(api,SavedDraft(input));
        var window=new QuotationEditorWindow(vm){Width=1200,Height=900,Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            window.Show();if(maximized)window.WindowState=WindowState.Maximized;
            await Idle();window.UpdateLayout();
            var originalSize=window.RenderSize;var originalState=window.WindowState;
            var scroll=(ScrollViewer)window.FindName("EditorScroll");
            scroll.ScrollToBottom();await Idle();window.UpdateLayout();
            AssertCompactFeeTable(window,1);
            var table=(DataGrid)window.FindName("LinesGrid");var compactHeight=table.ActualHeight;
            var previousHeight=window.ActualHeight;
            for(var i=0;i<20;i++)
            {
                Click(window,"AddLineButton");await Idle();
                var line=vm.Lines.Last();line.Description="Phí bốc xếp";line.Quantity="1";line.UnitPrice="100";
                await Idle();window.UpdateLayout();
                if(maximized)Assert.Equal(originalSize,window.RenderSize);
                else Assert.True(window.ActualHeight>=previousHeight-0.01);
                previousHeight=window.ActualHeight;
                Assert.Equal(originalState,window.WindowState);AssertFooterAtWindowBottom(window);
            }
            Assert.True(table.ActualHeight>compactHeight);
            if(!maximized)
            {
                var maximumHeight=Math.Max(window.MinHeight,SystemParameters.WorkArea.Height-24);
                var hasVerticalHeadroom=originalSize.Height<maximumHeight-1;
                if(hasVerticalHeadroom)Assert.True(window.ActualHeight>originalSize.Height);
                else Assert.InRange(Math.Abs(window.ActualHeight-originalSize.Height),0,1);
                Assert.InRange(window.ActualHeight,maximumHeight-1,maximumHeight+1);
                Assert.True(scroll.ScrollableHeight > 0);
                AssertFooterAtWindowBottom(window);
            }
            AssertCompactFeeTable(window, vm.Lines.Count);
            var beforeSave=window.RenderSize;
            var save=(Button)window.FindName("SaveButton");
            save.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            await Idle();scroll.ScrollToBottom();await Idle();window.UpdateLayout();
            Assert.True(vm.Saved);Assert.Equal(1,api.Writes);
            Assert.Equal(beforeSave,window.RenderSize);Assert.Equal(originalState,window.WindowState);
            previousHeight=window.ActualHeight;
            while(vm.Lines.Count>1)
            {
                vm.Selected=vm.Lines.Last();Click(window,"RemoveLineButton");await Idle();window.UpdateLayout();
                if(maximized)Assert.Equal(originalSize,window.RenderSize);
                else Assert.True(window.ActualHeight<=previousHeight+0.01);
                previousHeight=window.ActualHeight;
            }
            await Idle();scroll.ScrollToBottom();await Idle();window.UpdateLayout();
            AssertCompactFeeTable(window,1);AssertFooterAtWindowBottom(window);
            Assert.InRange(Math.Abs(table.ActualHeight-compactHeight),0,1);
            if(!maximized)Assert.InRange(Math.Abs(window.ActualHeight-originalSize.Height),0,1);
            var root=(FrameworkElement)window.Content;
            var card=(FrameworkElement)window.FindName("ChargesCard");var footer=(FrameworkElement)window.FindName("EditorFooter");
            if(!maximized)Assert.InRange(footer.TranslatePoint(new Point(),root).Y-card.TranslatePoint(new Point(0,card.ActualHeight),root).Y,0,26);
        }
        finally{window.Close();}
    });
    [Fact]public void DescriptionErrorAppearsBelowItsInputWhileTypingAndClearsWhenCorrected()=>TripPlanningWorkflowTests.Sta(async()=>
    {
        var vm=new QuotationEditorViewModel(new Client()){SelectedRequest=new(7,"REQ-TEST","Khách mẫu","test@example.invalid","0901234567")};
        var line=new QuotationEditorLine{Quantity="1",UnitPrice="100"};vm.Lines.Add(line);
        var window=new QuotationEditorWindow(vm){Opacity=0,ShowInTaskbar=false,ShowActivated=false,Width=1000,Height=700};
        try
        {
            window.Show();await Idle();window.UpdateLayout();var root=(FrameworkElement)window.Content;
            var input=Visuals<TextBox>(root).Single(t=>t.Name=="DescriptionField");
            Assert.Empty(line.DescriptionError);
            input.Text="123";input.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();await Idle();window.UpdateLayout();
            var error=Assert.Single(Visuals<TextBlock>(root),t=>t.Visibility==Visibility.Visible&&t.Text==line.DescriptionError);
            Assert.Contains("chữ cái",error.Text);
            var fieldBottom=input.TranslatePoint(new Point(0,input.ActualHeight),root).Y;
            Assert.True(error.TranslatePoint(new Point(),root).Y>=fieldBottom-1);
            var save=(FrameworkElement)window.FindName("SaveButton");
            Assert.InRange(save.TranslatePoint(new Point(0,save.ActualHeight),root).Y,0,root.ActualHeight);
            input.Text="Phí bốc xếp đợt 2";input.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();await Idle();
            Assert.Empty(line.DescriptionError);Assert.Equal(Visibility.Collapsed,error.Visibility);
        }
        finally{window.Close();}
    });
}
