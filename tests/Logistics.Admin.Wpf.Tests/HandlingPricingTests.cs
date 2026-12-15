using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Quotations;
namespace Logistics.Admin.Wpf.Tests;
public sealed partial class QuotationEditorTests
{
    [Fact] public void SavedRouteCanSaveUnrelatedFieldsWithoutRepricingAndShowsHistoricalBasis()
    {
        var detail=Detail() with { Route=new(1,9,"Xe mẫu",5,250000,0,30000,[new(1,"Pickup","Điểm lấy"),new(2,"Delivery","Điểm giao")]) };
        var vm=new QuotationEditorViewModel(new Client(),detail){SelectedVehicle=new(9,"Xe mẫu",900)};Assert.True(vm.CanSave);Assert.NotNull(vm.BuildInput());Assert.Contains("Căn cứ giá đã lưu",vm.RouteSummary);
        Assert.Null(vm.BuildInput()!.RoutePricingReceipt);
    }
    [Fact] public void StopChoiceIsUnknownByDefaultAndStaysAttachedToIdentityWhenReordered()
    {
        var a=new TransportRequestStopEditorItem();var b=new TransportRequestStopEditorItem();Assert.Null(a.HandlingProvider);
        a.HandlingProvider="CUSTOMER";b.HandlingProvider="COMPANY";var key=a.ClientKey;a.SequenceNumber=2;b.SequenceNumber=1;
        Assert.Equal(key,a.ClientKey);Assert.Equal("CUSTOMER",a.HandlingProvider);Assert.Equal("COMPANY",b.HandlingProvider);
        Assert.Contains("Khách",a.HandlingLabel);Assert.Contains("công ty",b.HandlingLabel);
    }
}
