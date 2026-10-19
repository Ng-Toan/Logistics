using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Requests;

namespace Logistics.Admin.Wpf.Tests;

public sealed partial class TransportRequestEditorValidationTests
{
    [Fact] public void TwoPickupsOneDelivery_TotalsAndPayloadUseWholeLots_AndSwitchingKeepsEdits() => OnSta(()=>
    {
        var requests=new Requests { CreateResponse=input=>
        {
            Assert.Equal(750m,input.CargoLots.Sum(l=>l.WeightKg)); Assert.Equal(3m,input.CargoLots.Sum(l=>l.VolumeM3));
            Assert.Equal(input.Stops[0].ClientKey,input.CargoLots[0].PickupStopKey);
            Assert.Equal(input.Stops[1].ClientKey,input.CargoLots[1].PickupStopKey);
            Assert.All(input.CargoLots,l=>Assert.Equal(input.Stops[2].ClientKey,l.DeliveryStopKey));
            return Task.FromResult(Reply(input));
        }};
        var vm=Editor(requests); Fill(vm); vm.AddPickupCommand.Execute(null);
        var second=vm.Stops[1]; second.ContactName="Kho tổng hợp B"; second.ContactPhone="+84 28 3822 1234";
        second.Address="Địa chỉ tổng hợp B"; second.LatitudeText="10.1"; second.LongitudeText="106.1";
        var a=vm.CargoLots[0]; var b=vm.CargoLots[1];
        a.CargoName="Gạo"; a.QuantityText="10"; a.Unit="bao"; a.WeightKgText="250"; a.VolumeM3Text="0.5";
        b.CargoName="Trái cây"; b.QuantityText="50"; b.Unit="thùng"; b.WeightKgText="500"; b.VolumeM3Text="2.5";
        b.PickupStopKey=second.ClientKey; vm.SelectedLot=a; vm.SelectedTabIndex=1; vm.SelectedLot=b; vm.SelectedTabIndex=2;
        Assert.Contains("750 kg",vm.TotalsText); Assert.Contains("3 m³",vm.TotalsText); Assert.Equal("250",a.WeightKgText);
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

    [Theory][InlineData("QuantityText","0")][InlineData("WeightKgText","-1")][InlineData("VolumeM3Text","0")]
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
        Assert.Equal("2026-10-21 01:00",reopened.Stops[0].WindowEndText);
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
