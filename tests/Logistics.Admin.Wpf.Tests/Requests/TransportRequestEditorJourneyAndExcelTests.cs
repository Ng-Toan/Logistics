using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Requests;
using Logistics.Contracts.Customers;
using Logistics.Contracts.Geospatial;
using Logistics.Contracts.TransportRequests;
using System.Net;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows;

namespace Logistics.Admin.Wpf.Tests;

public sealed partial class TransportRequestEditorValidationTests
{
    private sealed class JourneyGeo : IGeoApiClient,IReverseGeoApiClient
    {
        public Task<GeocodeResponse> GeocodeAsync(GeocodeRequest r,CancellationToken t)=>Task.FromResult(new GeocodeResponse([]));
        public Task<GeocodeResponse> ReverseAsync(CoordinateDto p,CancellationToken t)=>Task.FromResult(new GeocodeResponse([new("Kho mới tại ghim, cổng 8, đường tổng hợp",new(){Latitude=11,Longitude=107},null,null)]));
        public Task<ServiceAreaResponse> ValidateServiceAreaAsync(CoordinateDto p,CancellationToken t)=>Task.FromResult(new ServiceAreaResponse(p,true,null,"fixture"));
        public Task<RouteResponse> CalculateRouteAsync(RouteRequest r,CancellationToken t)=>throw new InvalidOperationException("Must not route");
    }
    [Fact]public void MapSaveReopenMovePinSaveSubmit_WithSampleLotsAndTwoEditorConflict_Fixture()=>OnSta(()=>
    {
        // DTO-backed server fixture, not PostgreSQL. Real editor, map session and receipt-application code.
        TransportRequestDetailResponse? stored=null;var events=new List<string>();var version=0L;
        TransportRequestDetailResponse Persist(TransportRequestDraftInput input)
        {
            var result=Reply(input);version++;
            stored=result with {Request=result.Request with {RowVersion=version,TotalWeightKg=750,TotalVolumeM3=3},
                Stops=result.Stops.OrderBy(s=>s.SequenceNumber).ToArray(),CargoLots=result.CargoLots.OrderBy(l=>l.Id).ToArray()};
            return stored;
        }
        var requests=new Requests
        {
            CreateResponse=i=>{events.Add("POST draft");return Task.FromResult(Persist(i));},
            DetailResponse=_=>Task.FromResult(stored!),
            UpdateResponse=(_,i)=>
            {
                events.Add("PUT draft");
                if(i.RowVersion!=stored!.Request.RowVersion)throw new AuthenticationApiException("Yêu cầu đã thay đổi",HttpStatusCode.Conflict);
                Assert.Equal(stored.Stops.Select(s=>s.Id),i.Stops.Select(s=>s.Id!.Value));
                return Task.FromResult(Persist(i));
            },
            SubmitResponse=(_,i)=>
            {
                events.Add("POST submit");Assert.Equal(stored!.Request.RowVersion,i.RowVersion);
                stored=stored with {Request=stored.Request with {Status="PendingReview",RowVersion=++version}};return Task.FromResult(stored);
            }
        };
        var vm=Editor(requests);Fill(vm);vm.AddPickupCommand.Execute(null);var second=vm.Stops[1];
        second.HandlingProvider="CUSTOMER";second.ContactName="Kho B";second.ContactPhone="0901234567";second.Address="Địa chỉ dài kho B, cổng tiếp nhận số 5, đường tổng hợp";
        second.LatitudeText="10.2";second.LongitudeText="106.2";
        var rice=vm.CargoLots[0];var fruit=vm.CargoLots[1];rice.CargoName="Gạo";rice.QuantityText="10";rice.Unit="bao";rice.WeightKgText="250";rice.VolumeM3Text="0.5";
        fruit.CargoName="Trái cây";fruit.QuantityText="50";fruit.Unit="thùng";fruit.WeightKgText="500";fruit.VolumeM3Text="2.5";fruit.PickupStopKey=second.ClientKey;
        vm.RequestedPickupText="2030-10-20 08:00";vm.RequestedDeliveryText="2030-10-20 18:00";
        vm.Stops[0].Note="Ghi chú dài: gọi trước khi tới cổng, giữ nguyên số kho và thông tin liên hệ.";
        vm.Stops[0].WindowStartText="2030-10-20 08:00";vm.Stops[0].WindowEndText="2030-10-20 10:00";
        rice.HandlingNote="Giữ khô ráo";fruit.HandlingNote="Tránh đè nặng";
        void Map(TransportRequestEditorViewModel editor,bool reverse)
        {
            var before=editor.Stops.Select(s=>s.Id).ToArray();var flow=new RequestLocationSelectionFlow(()=>editor.Stops,()=>editor.CargoLots);
            Assert.Equal(3,flow.Request.Stops.Count);Assert.Equal(2,flow.Request.CargoLinks.Count);
            Task<LocationSelectionOutcome> Apply(RequestLocationsSelection s,CancellationToken t)=>flow.ConfirmAndApplyAsync(s,(r,_)=>Task.FromResult(new RequestLocationConfirmationResponse("fixture",true)),t);
            using var map=new RequestMapViewModel(flow.Request,new JourneyGeo(),Apply);map.Start();
            if(reverse)
            {
                map.PinCommand.Execute(null);map.Pick(new(){Latitude=10.7654325,Longitude=106.1234565});
                Assert.True(map.Points[0].AddressDecisionRequired);map.UsePinAddressCommand.Execute(null);
            }
            foreach(var p in map.Points)p.Confirm();map.ApplyAsync(Apply).GetAwaiter().GetResult();Assert.NotNull(map.Result);
            Assert.Equal(before,editor.Stops.Select(s=>s.Id));
        }
        Map(vm,false);vm.SaveCommand.Execute(null);Assert.NotNull(stored);Assert.NotNull(vm.SavedResult);
        var baseline=stored!;Assert.Equal(750,stored!.Request.TotalWeightKg);Assert.Equal(3,stored.Request.TotalVolumeM3);
        var reopened=new TransportRequestEditorViewModel(requests,new Customers(),new EditorClock());reopened.InitializeAsync(1).GetAwaiter().GetResult();
        var stale=new TransportRequestEditorViewModel(requests,new Customers(),new EditorClock());stale.InitializeAsync(1).GetAwaiter().GetResult();
        Assert.Equal(vm.Stops[0].Note,reopened.Stops[0].Note);Assert.Empty(reopened.Stops[0].WindowEndText);
        Map(reopened,true);Assert.Equal("10.765433",reopened.Stops[0].LatitudeText);Assert.Equal("106.123457",reopened.Stops[0].LongitudeText);
        reopened.SaveCommand.Execute(null);Assert.True(stored!.Request.RowVersion>baseline.Request.RowVersion);
        Assert.Equal("Kho mới tại ghim, cổng 8, đường tổng hợp",stored.Stops[0].Address);Assert.NotNull(stored.Stops[0].LocationConfirmedAt);
        stale.Stops[0].Note="Nội dung của phiên thứ hai";stale.SaveCommand.Execute(null);
        Assert.True(stale.HasUnsavedChanges);Assert.Contains("Dữ liệu đang nhập vẫn được giữ",stale.StatusMessage);Assert.Equal("Nội dung của phiên thứ hai",stale.Stops[0].Note);
        Assert.NotEqual(stale.Stops[0].Note,stored.Stops[0].Note);
        // Save closes a real editor; sending must reopen rather than reuse its completed VM.
        var sender=new TransportRequestEditorViewModel(requests,new Customers(),new EditorClock());sender.InitializeAsync(1).GetAwaiter().GetResult();
        sender.SubmitCommand.Execute(null);Assert.Equal("PendingReview",stored.Request.Status);
        Assert.Equal(new[]{"PUT draft","POST submit"},events.TakeLast(2));
        Assert.Equal(baseline.Stops.Select(s=>s.Id),stored.Stops.Select(s=>s.Id));Assert.Equal(baseline.CargoLots.Select(l=>l.Id),stored.CargoLots.Select(l=>l.Id));
        Assert.Equal(baseline.CargoLots.Select(l=>(l.PickupStopId,l.DeliveryStopId,l.Quantity,l.WeightKg,l.VolumeM3,l.HandlingNote)),stored.CargoLots.Select(l=>(l.PickupStopId,l.DeliveryStopId,l.Quantity,l.WeightKg,l.VolumeM3,l.HandlingNote)));
        Assert.Equal(baseline.RequestedPickupAt,stored.RequestedPickupAt);Assert.Equal(baseline.Stops[0].Note,stored.Stops[0].Note);
        var pending=new TransportRequestEditorViewModel(requests,new Customers(),new EditorClock());pending.InitializeAsync(1).GetAwaiter().GetResult();Assert.False(pending.CanEdit);
    });
}

public sealed partial class TransportRequestEditorValidationTests
{
    [Fact] public void TwoPickupsOneDelivery_TotalsAndPayloadUseWholeLots_AndSwitchingKeepsEdits() => OnSta(()=>
    {
        var requests=new Requests { CreateResponse=input=>
        {
            Assert.Equal(750m,input.CargoLots.Sum(l=>l.WeightKg)); Assert.All(input.CargoLots,l=>Assert.Null(l.VolumeM3));
            Assert.Equal(input.Stops[0].ClientKey,input.CargoLots[0].PickupStopKey);
            Assert.Equal(input.Stops[1].ClientKey,input.CargoLots[1].PickupStopKey);
            Assert.All(input.CargoLots,l=>Assert.Equal(input.Stops[2].ClientKey,l.DeliveryStopKey));
            return Task.FromResult(Reply(input));
        }};
        var vm=Editor(requests); Fill(vm); vm.AddPickupCommand.Execute(null);
        var second=vm.Stops[1]; second.HandlingProvider="CUSTOMER";second.ContactName="Kho tổng hợp B"; second.ContactPhone="+84 28 3822 1234";
        second.Address="Địa chỉ tổng hợp B"; second.LatitudeText="10.1"; second.LongitudeText="106.1";
        var a=vm.CargoLots[0]; var b=vm.CargoLots[1];
        a.CargoName="Gạo"; a.QuantityText="10"; a.Unit="bao"; a.WeightKgText="250"; a.VolumeM3Text="0.5";
        b.CargoName="Trái cây"; b.QuantityText="50"; b.Unit="thùng"; b.WeightKgText="500"; b.VolumeM3Text="2.5";
        b.PickupStopKey=second.ClientKey; vm.SelectedLot=a; vm.SelectedTabIndex=1; vm.SelectedLot=b; vm.SelectedTabIndex=2;
        Assert.Contains("750 kg",vm.TotalsText); Assert.DoesNotContain("m³",vm.TotalsText); Assert.Equal("250",a.WeightKgText);
        vm.SaveCommand.Execute(null); Assert.NotNull(vm.SavedResult); Assert.False(vm.HasUnsavedChanges);
    });

    [Fact] public void ReorderPreservesLinks_DeletingUsedPointNamesTheLots() => OnSta(()=>
    {
        var vm=Editor(new()); Fill(vm); vm.AddDeliveryCommand.Execute(null); var extra=vm.SelectedStop!;
        vm.CargoLots[0].CargoName="Gạo"; vm.CargoLots[1].CargoName="Trái cây"; vm.CargoLots[1].DeliveryStopKey=extra.ClientKey;
        var key=extra.ClientKey; vm.MoveStopUpCommand.Execute(null);
        Assert.Equal(key,vm.CargoLots[1].DeliveryStopKey); Assert.Equal(2,extra.SequenceNumber);
        string? warning=null; vm.WarningRequested+=s=>warning=s; vm.RemoveStopCommand.Execute(null);
        Assert.Contains("Trái cây",warning); Assert.Contains(extra,vm.Stops);
        vm.CargoLots[1].DeliveryStopKey=vm.Stops.Last().ClientKey; vm.RemoveStopCommand.Execute(null); Assert.DoesNotContain(extra,vm.Stops);
    });

    [Fact] public void DraftAndSubmissionHaveDifferentRequirements_WithoutRedErrorsAtOpen() => OnSta(()=>
    {
        var requests=new Requests(); var vm=Editor(requests); Assert.Empty(vm.ValidationIssues);
        vm.SubmitCommand.Execute(null); Assert.Equal(0,requests.Calls); Assert.Contains(vm.ValidationIssues,i=>i.TabIndex==1);
        Assert.Contains(vm.ValidationIssues,i=>i.TabIndex==2);
        vm.SaveCommand.Execute(null); Assert.Equal(1,requests.Calls); // eligible customer; empty draft is allowed
        Fill(vm); foreach(var stop in vm.Stops) stop.SetLocationReceipt("");
        vm.SubmitCommand.Execute(null); Assert.Equal(1,requests.Calls); Assert.All(vm.Stops,s=>Assert.True(s.HasErrors));
    });

    [Theory][InlineData("QuantityText","0")][InlineData("WeightKgText","-1")]
    [InlineData("WeightKgText","1,5")][InlineData("WeightKgText","1 000")][InlineData("WeightKgText","1.0001")]
    [InlineData("WeightKgText","999999999999999999999999999999999")]
    public void InvalidLotFieldNavigatesToExactRowAndField_WithoutWrite(string field,string text) => OnSta(()=>
    {
        var requests=new Requests(); var vm=Editor(requests); Fill(vm); var lot=vm.CargoLots[1];
        lot.GetType().GetProperty(field)!.SetValue(lot,text); vm.SaveCommand.Execute(null);
        Assert.Equal(0,requests.Calls); var issue=vm.ValidationIssues.First(i=>ReferenceEquals(i.Row,lot)&&i.Field==field);
        vm.NavigateIssue(issue); Assert.Same(lot,vm.SelectedLot); Assert.Equal(2,vm.SelectedTabIndex);
        Assert.NotEmpty(lot.GetErrors(field).Cast<string>()); Assert.Equal(text,lot.GetType().GetProperty(field)!.GetValue(lot));
    });

    [Theory][InlineData(false)][InlineData(true)]
    public void ForeignOrWrongKindLinkIsBlockedBeforeHttp(bool foreign) => OnSta(()=>
    {
        var requests=new Requests(); var vm=Editor(requests); Fill(vm);
        vm.CargoLots[1].DeliveryStopKey=foreign?Guid.NewGuid():vm.Stops[0].ClientKey; vm.SaveCommand.Execute(null);
        Assert.Equal(0,requests.Calls); Assert.Contains(vm.ValidationIssues,i=>ReferenceEquals(i.Row,vm.CargoLots[1])&&i.Field=="DeliveryStopKey");
    });

    [Fact] public void DirtyStateIgnoresSelection_ClearsWhenEditsReverted_AndConflictKeepsInput() => OnSta(()=>
    {
        var requests=new Requests(); var vm=new TransportRequestEditorViewModel(requests,new Customers(),new EditorClock());
        vm.InitializeAsync().GetAwaiter().GetResult(); Assert.False(vm.HasUnsavedChanges);
        vm.SelectedTabIndex=1; Assert.False(vm.HasUnsavedChanges);
        vm.SelectedCustomerId=1; Assert.True(vm.HasUnsavedChanges); vm.SelectedCustomerId=null; Assert.False(vm.HasUnsavedChanges);
        vm.SelectedCustomerId=1; Fill(vm); var selected=vm.CargoLots[0]; vm.SelectedLot=selected;
        requests.CreateResponse=_=>throw new AuthenticationApiException("Phiên bản thay đổi",HttpStatusCode.Conflict);
        vm.SaveCommand.Execute(null); Assert.Same(selected,vm.SelectedLot); Assert.True(vm.HasUnsavedChanges);
        Assert.Contains("Dữ liệu đang nhập vẫn được giữ",vm.StatusMessage); Assert.Equal("10",selected.WeightKgText);
    });

    [Fact] public void PhoneFieldReportsOnBlurAndNormalizesOnlyPayload() => OnSta(()=>
    {
        var requests=new Requests { CreateResponse=input=> { Assert.Equal("02838221234",input.Stops[0].ContactPhone); return Task.FromResult(Reply(input)); } };
        var vm=Editor(requests); Fill(vm); var stop=vm.Stops[0]; stop.ContactPhone="123";
        vm.ValidateField(stop,"ContactPhone"); Assert.True(stop.HasErrors); vm.SaveCommand.Execute(null); Assert.Equal(0,requests.Calls);
        stop.ContactPhone="+84 (28) 3822-1234"; Assert.False(stop.GetErrors("ContactPhone").Cast<string>().Any());
        vm.SaveCommand.Execute(null); Assert.NotNull(vm.SavedResult); Assert.Equal("+84 (28) 3822-1234",stop.ContactPhone);
    });

    [Theory][InlineData(900,620)][InlineData(1220,820)][InlineData(1800,1000)]
    public void ActualEditorLayoutKeepsActionsVisibleAndEditsSurviveSelection(double width,double height) => OnSta(()=>
    {
        var vm=Editor(new()); Fill(vm); var window=new TransportRequestEditorWindow(vm,confirmDiscard:()=>true);
        try
        {
            vm.SelectedTabIndex=1; var root=(FrameworkElement)window.Content; Layout(root,width,height);
            var editor=(TextBox)window.FindName("StopContact"); var stop=vm.SelectedStop!;
            editor.Text="Liên hệ vừa nhập";
            vm.SelectedStop=vm.Stops[0]; vm.SelectedTabIndex=2; vm.SelectedTabIndex=1;
            Layout(root,width,height);
            Assert.Equal("Liên hệ vừa nhập",stop.ContactName);
            var save=(Button)window.FindName("SaveDraftButton"); var submit=(Button)window.FindName("SubmitRequestButton");
            var bounds=submit.TransformToAncestor(root).TransformBounds(new Rect(submit.RenderSize));
            Assert.InRange(bounds.Right,0,root.ActualWidth); Assert.InRange(bounds.Bottom,0,root.ActualHeight);
            Assert.True(save.ActualWidth>60); Assert.NotEmpty(Visuals<TextBox>(root));
            var dir=Environment.GetEnvironmentVariable("LOGISTICS_UX_RENDER_DIR");
            if(!string.IsNullOrWhiteSpace(dir))
            {
                System.IO.Directory.CreateDirectory(dir);
                for(var tab=0;tab<3;tab++)
                {
                    vm.SelectedTabIndex=tab; Layout(root,width,height);
                    foreach(var picker in Visuals<RequestDateTimePicker>(root)) picker.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                    root.UpdateLayout();
                    var bitmap=new RenderTargetBitmap((int)width,(int)height,96,96,PixelFormats.Pbgra32);
                    var background=new DrawingVisual(); using(var dc=background.RenderOpen()) dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(245,247,251)),null,new Rect(0,0,width,height));
                    bitmap.Render(background);
                    bitmap.Render(root); var encoder=new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var stream=System.IO.File.Create(System.IO.Path.Combine(dir,$"editor-tab{tab}-layout-{width}-{height}.png")); encoder.Save(stream);
                }
            }
        }
        finally { window.Close(); }
    });

    [Fact] public void ClosingUnchangedDoesNotAsk_ButPendingEditAsksAndCanKeepTheWindow() => OnSta(()=>
    {
        var vm=new TransportRequestEditorViewModel(new Requests(),new Customers(),new EditorClock()); vm.InitializeAsync().GetAwaiter().GetResult();
        var asks=0; var window=new TransportRequestEditorWindow(vm,confirmDiscard:()=>{asks++;return false;});
        var closing=typeof(TransportRequestEditorWindow).GetMethod("Window_Closing",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
        var clean=new System.ComponentModel.CancelEventArgs(); closing.Invoke(window,[null,clean]); Assert.Equal(0,asks); Assert.False(clean.Cancel);
        vm.SelectedCustomerId=1; var dirty=new System.ComponentModel.CancelEventArgs(); closing.Invoke(window,[null,dirty]);
        Assert.True(dirty.Cancel); Assert.Equal(1,asks); vm.SelectedCustomerId=null; window.Close();
    });

    [Fact] public void DatePlaceholderIsVietnameseAndPartialTimeNeverBecomesMidnight() => OnSta(()=>
    {
        var picker=new RequestDateTimePicker(); Layout(picker,420,42);
        picker.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        var date=(DatePicker)picker.FindName("DatePart"); date.ApplyTemplate();
        var text=(System.Windows.Controls.Primitives.DatePickerTextBox)date.Template.FindName("PART_TextBox",date); text.ApplyTemplate();
        var watermark=(ContentControl)text.Template.FindName("PART_Watermark",text);
        Assert.Equal("Chọn ngày",watermark.Content);
        date.SelectedDate=new DateTime(2030,1,2); Assert.Contains("--:--",picker.Text); Assert.DoesNotContain("00:00",picker.Text);
        picker.Text=""; Layout(picker,420,42);
        Assert.Contains(Visuals<TextBlock>(text),t=>t.Text=="Chọn ngày");
        Assert.DoesNotContain(Visuals<TextBlock>(text),t=>t.Text=="Select a date");
    });

    [Fact] public void ActualFieldShowsValidationErrorAndClearsAfterEditing() => OnSta(()=>
    {
        var vm=Editor(new()); Fill(vm); vm.CargoLots[1].QuantityText="0"; vm.SaveCommand.Execute(null);
        var window=new TransportRequestEditorWindow(vm,confirmDiscard:()=>true);
        try
        {
            var root=(FrameworkElement)window.Content; Layout(root,1220,820);
            var input=(TextBox)window.FindName("CargoQuantity"); Assert.True(Validation.GetHasError(input));
            Assert.Contains("Số lượng",Validation.GetErrors(input).Single().ErrorContent.ToString());
            input.Text="2.5"; Layout(root,1220,820); Assert.False(Validation.GetHasError(input));
            Assert.DoesNotContain(vm.ValidationIssues,i=>ReferenceEquals(i.Row,vm.CargoLots[1])&&i.Field=="QuantityText");
        }
        finally { window.Close(); }
    });

    [Fact] public void SaveAndReopenFixtureRetainsNotesWindowsLinksAndCleanState() => OnSta(()=>
    {
        var requests=new Requests { CreateResponse=input=>Task.FromResult(Reply(input)) }; var vm=Editor(requests); Fill(vm);
        vm.Stops[0].Note="Giữ ghi chú tại kho"; vm.Stops[0].WindowStartText="2026-10-20 23:00"; vm.Stops[0].WindowEndText="2026-10-21 01:00";
        vm.CargoLots[0].HandlingNote="Giữ khô ráo"; vm.SaveCommand.Execute(null); var detail=vm.SavedResult!;
        Assert.NotNull(detail); requests.DetailResponse=_=>Task.FromResult(detail with { Stops=detail.Stops.OrderBy(s=>s.SequenceNumber).ToArray() });
        var reopened=new TransportRequestEditorViewModel(requests,new Customers(),new EditorClock()); reopened.InitializeAsync(1).GetAwaiter().GetResult();
        Assert.False(reopened.HasUnsavedChanges); Assert.Equal("Giữ ghi chú tại kho",reopened.Stops[0].Note);
        Assert.Empty(reopened.Stops[0].WindowEndText);
        var lot=reopened.CargoLots.Single(l=>l.Id==vm.CargoLots[0].Id); Assert.Equal("Giữ khô ráo",lot.HandlingNote);
        Assert.Equal(reopened.Stops[0].ClientKey,lot.PickupStopKey);
        reopened.Stops[0].ContactName="Sửa tạm"; Assert.True(reopened.HasUnsavedChanges);
        reopened.Stops[0].ContactName=vm.Stops[0].ContactName; Assert.False(reopened.HasUnsavedChanges);
    });

    [Fact] public void PendingReviewCannotOpenAsEditableDraft() => OnSta(()=>
    {
        var detail=Reply(new Logistics.Contracts.TransportRequests.CreateTransportRequestDraftRequest { CustomerId=1 });
        var requests=new Requests { DetailResponse=_=>Task.FromResult(detail with { Request=detail.Request with { Status="PendingReview" } }) };
        var vm=new TransportRequestEditorViewModel(requests,new Customers(),new EditorClock()); vm.InitializeAsync(1).GetAwaiter().GetResult();
        Assert.False(vm.CanEdit); Assert.Contains("Chỉ mở sửa",vm.StatusMessage); Assert.Equal(0,requests.Calls);
    });
}

public sealed partial class TransportRequestEditorValidationTests
{
    private static TransportRequestImportResult ExcelInput()
    {
        var pickup = Guid.NewGuid(); var other = Guid.NewGuid(); var delivery = Guid.NewGuid();
        return new()
        {
            TemplateVersion = 1, CustomerCode = "CUS000001", Customer = new(1, "CUS000001", "Fixture"),
            Stops = [new() { ClientKey = pickup, Code = "L1", Row = 2, StopType = "PICKUP", SequenceNumber = 1,
                HandlingProvider = "CUSTOMER", ContactName = "Người lấy", ContactPhone = "0901234567", Address = "Địa chỉ lấy" },
                new() { ClientKey = other, Code = "L2", Row = 3, StopType = "PICKUP", SequenceNumber = 2,
                    HandlingProvider = "CUSTOMER", ContactName = "Người lấy khác", ContactPhone = "0901234567", Address = "Địa chỉ lấy khác" },
                new() { ClientKey = delivery, Code = "G1", Row = 4, StopType = "DELIVERY", SequenceNumber = 3,
                    HandlingProvider = "CUSTOMER", ContactName = "Người nhận", ContactPhone = "0912345678", Address = "Địa chỉ giao" }],
            CargoLots = [new() { Code = "LO1", Row = 2, CargoName = "Hàng thứ nhất", Unit = "kiện", Quantity = 10, WeightKg = 100,
                PickupStopKey = pickup, DeliveryStopKey = delivery, PickupStopCode = "L1", DeliveryStopCode = "G1" },
                new() { Code = "LO2", Row = 3, CargoName = "Hàng thứ hai", Unit = "kiện", Quantity = 2, WeightKg = 20,
                    PickupStopKey = pickup, DeliveryStopKey = delivery, PickupStopCode = "L1", DeliveryStopCode = "G1" }]
        };
    }
    private static TransportRequestEditorViewModel ExcelEditor(TransportRequestImportResult input, Requests? api = null)
    {
        var vm = new TransportRequestEditorViewModel(api ?? new Requests(), new Customers(), new EditorClock());
        Assert.True(vm.InitializeFromExcelAsync(input).GetAwaiter().GetResult()); return vm;
    }
    private static TransportRequestDetailResponse ExcelReply(TransportRequestDraftInput input)
        => Reply(input) with { Request = Summary() with { SourceType = "Excel" } };

    [Fact] public void ExcelApply_PreservesGraphSourcePhoneAndUnsavedStateWithoutAnyWrites() => OnSta(() =>
    {
        var input = ExcelInput(); var api = new Requests(); var vm = ExcelEditor(input, api);
        Assert.Equal("Excel", vm.SourceType); Assert.True(vm.HasUnsavedChanges); Assert.True(vm.CanChooseCustomer);
        Assert.Equal(input.Stops.Select(s => s.ClientKey), vm.Stops.Select(s => s.ClientKey));
        Assert.Equal(input.CargoLots.Select(l => l.ClientKey), vm.CargoLots.Select(l => l.ClientKey));
        Assert.All(vm.CargoLots, l => Assert.Equal(vm.Stops[0].ClientKey, l.PickupStopKey));
        Assert.All(vm.Stops, s => { Assert.Null(s.Id); Assert.Empty(s.LatitudeText); Assert.Empty(s.LongitudeText); Assert.Null(s.LocationConfirmedAt); Assert.Null(s.LocationConfirmationToken); });
        Assert.Equal("0901234567", vm.Stops[0].ContactPhone); Assert.Equal(0, api.Calls);
        Assert.Empty(vm.ValidationMessages); Assert.Contains(vm.ValidationIssues, i => i.Severity == "Warning");
        vm.InitializeAsync().GetAwaiter().GetResult(); Assert.Equal(3, vm.Stops.Count); Assert.True(vm.HasUnsavedChanges);
    });

    [Fact] public void ExcelRawErrorsAndUnresolvedLinks_AreKeptAndRevalidatedAfterEditing() => OnSta(() =>
    {
        var input = ExcelInput(); input.Customer = null; input.CustomerCode = "UNKNOWN";
        input.RequestedPickupAt = null; input.RawValues["Thời gian lấy dự kiến"] = "ngày sai";
        input.CargoLots[0].Quantity = null; input.CargoLots[0].RawValues["Số lượng"] = "=1+2";
        input.CargoLots[0].DeliveryStopKey = null; input.CargoLots[0].DeliveryStopCode = "G99";
        input.Issues.Add(new("FormulaNotAllowed", "Error", "Sheet Lô hàng, dòng 2, cột Số lượng: không nhận công thức.", "Lô hàng", 2, "Số lượng", "CargoLots[0].Quantity"));
        var vm = ExcelEditor(input);
        Assert.Null(vm.SelectedCustomerId); Assert.Null(vm.CargoLots[0].DeliveryStopKey);
        Assert.Equal("=1+2", vm.CargoLots[0].QuantityText); Assert.Equal("ngày sai", vm.RequestedPickupText);
        Assert.Contains("G99", vm.CargoLots[0].ImportReferenceText);
        vm.CargoLots[0].CargoName = "Đổi trường không liên quan";
        Assert.Contains(vm.ValidationIssues, i => i.Field == "QuantityText" && i.Message.Contains("công thức"));
        vm.CargoLots[0].QuantityText = "2.5"; vm.CargoLots[0].DeliveryStopKey = vm.Stops[2].ClientKey;
        vm.RequestedPickupText = ""; vm.SelectedCustomerId = 1;
        Assert.DoesNotContain(vm.ValidationIssues, i => i.Severity == "Error");
        Assert.All(vm.Stops, s => { s.LatitudeText = "10"; s.LongitudeText = "106"; });
        Assert.Contains(vm.ValidationIssues, i => i.Severity == "Warning" && i.Message.Contains("bản đồ"));
        foreach (var s in vm.Stops) s.SetLocationReceipt("test-receipt");
        Assert.DoesNotContain(vm.ValidationIssues, i => i.Message.Contains("Chọn và xác nhận"));
    });

    [Fact] public void ExcelInvalidOrderTypeCodesAndNumbersHaveEditableFields() => OnSta(() =>
    {
        var input = ExcelInput(); input.Stops[0].SequenceNumber = null; input.Stops[0].RawValues["Thứ tự"] = "một";
        input.Stops[0].StopType = null; input.Stops[0].RawValues["Loại điểm"] = "sai loại";
        input.Stops[0].Code = "bad code"; input.CargoLots[0].DeclaredValue = null;
        input.CargoLots[0].RawValues["Giá trị khai báo"] = "1.001";
        var vm = ExcelEditor(input); var stop = vm.Stops[0];
        Assert.Equal("một", stop.SequenceText); Assert.Equal("sai loại", stop.StopTypeText);
        Assert.Contains(vm.ValidationIssues, i => ReferenceEquals(i.Row, stop) && i.Field == "SequenceText");
        stop.SequenceText = "1"; stop.StopTypeText = "Lấy"; stop.ImportCode = "L1";
        vm.CargoLots[0].DeclaredValueText = "9999999999999999.99";
        Assert.DoesNotContain(vm.ValidationIssues, i => i.Severity == "Error");
        Assert.Equal("9999999999999999.99", vm.CargoLots[0].DeclaredValueText);
    });

    [Fact] public void ExcelSave_UsesExcelSource_AndWarningDoesNotBlockDraft() => OnSta(() =>
    {
        var api = new Requests { CreateResponse = input =>
        { Assert.Equal("Excel", input.SourceType); Assert.Null(input.Stops[0].LocationConfirmationToken); return Task.FromResult(ExcelReply(input)); } };
        var vm = ExcelEditor(ExcelInput(), api);
        foreach (var stop in vm.Stops) { stop.LatitudeText = "10"; stop.LongitudeText = "106"; }
        vm.CargoLots[0].CargoName = "Sửa bằng tay vẫn nguồn Excel";
        vm.SaveCommand.Execute(null);
        Assert.Equal(1, api.Calls); Assert.NotNull(vm.SavedResult); Assert.Equal("Excel", vm.SourceType);
    });

    [Fact] public void ExcelSuccessfulCreateThenSubmitError_RetriesUpdateWithSavedIdsAndVersion() => OnSta(() =>
    {
        var updates = 0;
        var api = new Requests { CreateResponse = input => Task.FromResult(ExcelReply(input)),
            SubmitResponse = (_, _) => throw new AuthenticationApiException("Dữ liệu cần sửa", HttpStatusCode.BadRequest),
            UpdateResponse = (id, input) => { updates++; Assert.Equal(1, id); Assert.Equal(7, input.RowVersion);
                Assert.All(input.Stops, s => Assert.NotNull(s.Id)); return Task.FromResult(ExcelReply(input)); } };
        var vm = ExcelEditor(ExcelInput(), api);
        foreach (var stop in vm.Stops) { stop.LatitudeText = "10"; stop.LongitudeText = "106"; stop.SetLocationReceipt("fixture"); }
        vm.SubmitCommand.Execute(null);
        Assert.NotNull(vm.LastPersistedResult); Assert.Null(vm.SavedResult); Assert.True(vm.CanEdit);
        vm.SaveCommand.Execute(null); Assert.Equal(1, api.Calls); Assert.Equal(1, updates);
    });

    [Theory][InlineData("Manual", "Normal", true)][InlineData("Excel", "Normal", true)]
    [InlineData("FixedForm", "Normal", true)][InlineData("Excel", "Redelivery", false)]
    public void DraftEditingOnlyAddsExcelNormal(string source, string type, bool editable) => OnSta(() =>
    {
        var summary = Summary() with { SourceType = source, RequestType = type };
        Assert.Equal(editable, new TransportRequestListItem(summary).CanEditDraft);
        var api = new Requests { DetailResponse = _ => Task.FromResult(new TransportRequestDetailResponse(summary,
            "fixture@example.invalid", true, true, null, "InArea", null, null, null, [], [])) };
        var vm = new TransportRequestEditorViewModel(api, new Customers(), new EditorClock());
        vm.InitializeAsync(1).GetAwaiter().GetResult(); Assert.Equal(editable, vm.CanEdit);
        if (editable) { Assert.Equal(source, vm.SourceType); Assert.False(vm.HasUnsavedChanges); }
    });

    private sealed class PendingExcelCustomers(Task<IReadOnlyList<CustomerResponse>> pending) : ICustomerApiClient
    {
        public Task<IReadOnlyList<CustomerResponse>> GetListAsync(CancellationToken ct = default) => pending;
        public Task<CreateCustomerResponse> CreateAsync(CreateCustomerRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CustomerResponse> UpdateAsync(long id, UpdateCustomerRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SendVerificationEmailAsync(long id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeactivateAsync(long id, long version, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Theory][InlineData(false)][InlineData(true)]
    public void ExcelWaitsForBackgroundData_AndRechecksCustomerEligibility(bool eligible) => OnSta(() =>
    {
        var pending = new TaskCompletionSource<IReadOnlyList<CustomerResponse>>();
        var vm = new TransportRequestEditorViewModel(new Requests(), new PendingExcelCustomers(pending.Task), new EditorClock());
        var input = ExcelInput(); var initializing = vm.InitializeFromExcelAsync(input);
        Assert.Empty(vm.Stops); Assert.False(initializing.IsCompleted);
        var customer = new Customers().GetListAsync().Result.Single();
        pending.SetResult([customer with { IsActive = eligible }]);
        Assert.True(initializing.GetAwaiter().GetResult()); Assert.Equal(3, vm.Stops.Count);
        Assert.Equal(eligible ? 1L : null, vm.SelectedCustomerId);
        if (!eligible) Assert.Contains(vm.ValidationIssues, i => i.Field == "CustomerId");
    });

    [Fact] public void ExcelRawDateIsVisibleEditableInActualPickerAndCloseIsDirty() => OnSta(() =>
    {
        var input = ExcelInput(); input.RawValues["Thời gian lấy dự kiến"] = "99/10/2026 08:00";
        var vm = ExcelEditor(input); using var window = new WindowScope(new TransportRequestEditorWindow(vm, confirmDiscard: () => true));
        var root = (FrameworkElement)window.Window.Content;
        Layout(root, 1100, 760);
        var picker = Visuals<RequestDateTimePicker>(root).First(p => p.Text == "99/10/2026 08:00");
        Assert.True(picker.AllowRawText);
        Assert.Equal(Visibility.Visible, ((FrameworkElement)picker.FindName("RawTextPanel")).Visibility);
        Assert.Equal(picker.Text, ((TextBox)picker.FindName("RawDateInput")).Text);
        Assert.True(vm.HasUnsavedChanges);
        vm.RequestedPickupText = ""; Layout(root, 1100, 760);
        Assert.Equal(Visibility.Collapsed, ((FrameworkElement)picker.FindName("RawTextPanel")).Visibility);
    });
    private sealed class WindowScope(Window window) : IDisposable
    { public Window Window { get; } = window; public void Dispose() => Window.Close(); }

    [Fact] public void ExcelUnresolvedCustomerAndStopsNeverSelectFirstItemInActualControls() => OnSta(() =>
    {
        var input = ExcelInput(); input.Customer = null; input.CustomerCode = "UNKNOWN";
        input.CargoLots[0].PickupStopKey = input.CargoLots[0].DeliveryStopKey = null;
        var vm = ExcelEditor(input);
        using var scope = new WindowScope(new TransportRequestEditorWindow(vm, confirmDiscard: () => true));
        var root = (FrameworkElement)scope.Window.Content; Layout(root, 1100, 760);
        Assert.Equal(-1, ((ComboBox)scope.Window.FindName("CustomerInput")).SelectedIndex);
        Assert.Null(vm.SelectedCustomerId);
        vm.SelectedTabIndex = 2; Layout(root, 1100, 760);
        Assert.Equal(-1, ((ComboBox)scope.Window.FindName("CargoPickup")).SelectedIndex);
        Assert.Equal(-1, ((ComboBox)scope.Window.FindName("CargoDelivery")).SelectedIndex);
        Assert.Null(vm.CargoLots[0].PickupStopKey); Assert.Null(vm.CargoLots[0].DeliveryStopKey);
    });

    [Fact] public void ExcelLiveErrorsStayAtTheirFieldUntilActuallyFixed() => OnSta(() =>
    {
        var input = ExcelInput(); var vm = ExcelEditor(input);
        vm.RequestedPickupText = "ngày sai";
        Assert.NotEmpty(vm.RequestedPickupError);
        vm.SelectedCustomerId = 999;
        Assert.NotEmpty(vm.CustomerError);
        vm.Stops[1].SequenceText = "1";
        Assert.Contains(vm.ValidationIssues, i => i.Row == vm.Stops[1] && i.Field == "SequenceText");
        vm.CargoLots[0].CargoName = "Đổi tên hàng không xóa lỗi ngày hay khách";
        Assert.NotEmpty(vm.RequestedPickupError); Assert.NotEmpty(vm.CustomerError);
        vm.RequestedPickupText = ""; vm.SelectedCustomerId = 1; vm.Stops[1].SequenceText = "2";
        Assert.DoesNotContain(vm.ValidationIssues, i => i.Severity == "Error");
    });

    [Fact] public void ExcelTimesUseVietnamWallTimeAndPreserveOriginalSecondsWhenSaving() => OnSta(() =>
    {
        var input = ExcelInput(); var instant = DateTimeOffset.Parse("2030-10-27T01:30:45.123Z");
        input.RequestedPickupAt = instant; input.Stops[0].WindowStartAt = instant; input.Stops[0].WindowEndAt = instant.AddHours(1);
        var api = new Requests { CreateResponse = request =>
        {
            Assert.Equal(instant, request.RequestedPickupAt); Assert.Null(request.Stops[0].WindowStartAt);
            return Task.FromResult(ExcelReply(request));
        } };
        var vm = ExcelEditor(input, api); Assert.Equal("2030-10-27 08:30", vm.RequestedPickupText);
        Assert.Equal("2030-10-27 08:30", vm.Stops[0].WindowStartText);
        foreach (var stop in vm.Stops) { stop.LatitudeText = "10"; stop.LongitudeText = "106"; }
        vm.SaveCommand.Execute(null); Assert.Equal(1, api.Calls);
    });

    [Fact] public void ExcelMenuAndBusyCancelUseActualViewAndPackagedTemplate() => OnSta(() =>
    {
        var pending = new TaskCompletionSource<TransportRequestImportResult>();
        var api = new Requests { ImportResponse = _ => pending.Task, PageResponse = _ => Task.FromResult(new TransportRequestPageResponse([], 0, 1, 25)) };
        var list = new TransportRequestListViewModel(api); var opened = 0;
        var run = list.ExcelImport.RunAsync(() => "fixture.xlsx", _ => { opened++; return Task.CompletedTask; });
        var view = new RequestView(list); Layout(view, 1000, 700);
        var create = (Button)view.FindName("CreateRequestButton");
        var cancel = (Button)view.FindName("CancelExcelImportButton");
        Assert.False(create.IsEnabled); Assert.True(cancel.IsEnabled);
        Assert.Equal(new[] { "Nhập thủ công", "Nhập từ Excel", "Tạo từ mẫu khách quen", "Tải mẫu Excel" }, create.ContextMenu.Items.OfType<MenuItem>().Select(m => m.Header));
        Assert.True(System.IO.File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, "Templates", "TransportRequest_Excel_V1.xlsx")));
        cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); pending.SetResult(new()); run.GetAwaiter().GetResult();
        Layout(view, 1000, 700); Assert.Equal(0, opened); Assert.True(create.IsEnabled);
    });
}
