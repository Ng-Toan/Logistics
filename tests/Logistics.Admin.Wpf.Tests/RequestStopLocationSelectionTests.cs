using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;

namespace Logistics.Admin.Wpf.Tests;

public sealed class RequestStopLocationSelectionTests
{
    [Fact] public void EquivalentCoordinateFormatting_DoesNotInvalidateConfirmation()
    {
        var stop = new TransportRequestStopEditorItem { Address = "Địa chỉ cũ", LatitudeText = "10", LongitudeText = "106" };
        stop.SetLocationReceipt("mock-only");
        stop.LatitudeText = "10.0000"; stop.Address = " Địa chỉ cũ ";
        Assert.Equal("Đã xác nhận", stop.LocationConfirmationText);
        stop.LongitudeText = "106.1";
        Assert.Equal("Chưa xác nhận", stop.LocationConfirmationText);
    }
    [Fact]
    public void ManualEdit_InvalidatesPreviouslyReceivedReceipt()
    {
        var stop = new TransportRequestStopEditorItem { Address = "Địa chỉ cũ", LatitudeText = "10", LongitudeText = "106" };
        stop.SetLocationReceipt("receipt-test-only");
        stop.Address = "Địa chỉ mới";
        Assert.Null(stop.LocationConfirmationToken);
        Assert.Equal("Chưa xác nhận", stop.LocationConfirmationText);
    }
    [Fact]
    public void CargoComboboxIdentities_AreIndependentAcrossRows()
    {
        var pickup = Guid.NewGuid(); var alternate = Guid.NewGuid();
        var first = new TransportRequestCargoEditorItem { PickupStopKey = pickup };
        var second = new TransportRequestCargoEditorItem { PickupStopKey = pickup };
        first.PickupStopKey = alternate;
        Assert.Equal(pickup, second.PickupStopKey);
    }
    [Fact]
    public void Cancel_PreservesAllInput()
    {
        var stop = new TransportRequestStopEditorItem { Address = "Địa chỉ ban đầu" };
        Assert.False(stop.TryApplyLocationSelection(stop.CaptureLocationRequest(), null));
        Assert.Equal("Địa chỉ ban đầu", stop.Address);
        Assert.Empty(stop.LatitudeText);
    }

    [Fact]
    public void Selection_OnlyChangesTargetStopAndKeepsItsIdentity()
    {
        var first = new TransportRequestStopEditorItem { Id = 12, ContactName = "Người gửi" };
        var other = new TransportRequestStopEditorItem { Address = "Điểm khác" };
        var key = first.ClientKey;
        Assert.True(first.TryApplyLocationSelection(first.CaptureLocationRequest(),
            new(key, "Địa chỉ đã chọn", 10.772530m, 106.698036m)));
        Assert.Equal(key, first.ClientKey);
        Assert.Equal(12, first.Id);
        Assert.Equal("Người gửi", first.ContactName);
        Assert.Equal("Điểm khác", other.Address);
        Assert.Equal("10.772530", first.LatitudeText);
    }

    [Fact]
    public void LateResult_DoesNotOverwriteEditedAddress()
    {
        var stop = new TransportRequestStopEditorItem { Address = "Địa chỉ cũ" };
        var snapshot = stop.CaptureLocationRequest();
        stop.Address = "Địa chỉ vừa sửa";
        Assert.False(stop.TryApplyLocationSelection(snapshot,
            new(stop.ClientKey, "Địa chỉ trên Map", 10m, 106m)));
        Assert.Equal("Địa chỉ vừa sửa", stop.Address);
    }

    [Fact]
    public void WrongStopOrExcessPrecision_IsRejectedWithoutPartialChanges()
    {
        var stop = new TransportRequestStopEditorItem { Address = "Địa chỉ cũ" };
        var snapshot = stop.CaptureLocationRequest();
        Assert.False(stop.TryApplyLocationSelection(snapshot,
            new(Guid.NewGuid(), "Địa chỉ mới", 10m, 106m)));
        Assert.False(stop.TryApplyLocationSelection(snapshot,
            new(stop.ClientKey, "Địa chỉ mới", 10.1234567m, 106m)));
        Assert.Equal("Địa chỉ cũ", stop.Address);
        Assert.Empty(stop.LatitudeText);
    }
}
