namespace Logistics.Admin.Wpf.Tests;

public sealed partial class TransportRequestEditorValidationTests
{
    [Theory]
    [InlineData("", "", true)]
    [InlineData("2026-10-20 08:00", "", true)]
    [InlineData("", "2026-10-20 06:00", true)]
    [InlineData("2026-10-20 08:00", "2026-10-20 06:00", false)]
    [InlineData("2026-10-20 08:00", "2026-10-20 08:00", false)]
    [InlineData("2026-10-20 08:00", "2026-10-20 09:00", true)]
    [InlineData("2026-10-20 23:00", "2026-10-21 01:00", true)]
    public void RequestedTimes_BlockInvalidOrderAtDeliveryField(string pickup, string delivery, bool valid) => OnSta(() =>
    {
        var requests = new Requests(); var vm = Editor(requests);
        vm.RequestedPickupText = pickup;
        vm.RequestedDeliveryText = delivery;
        vm.SaveCommand.Execute(null);
        Assert.Equal(valid ? 1 : 0, requests.Calls);
        Assert.Equal(valid ? "" : "Giờ giao dự kiến phải sau giờ lấy dự kiến.", vm.RequestedDeliveryError);
        Assert.Equal(delivery, vm.RequestedDeliveryText);
        Assert.False(vm.IsBusy);
        if (!valid)
        {
            Assert.Equal(0, vm.SelectedTabIndex);
            vm.RequestedDeliveryText = "2026-10-21 09:00";
            Assert.Empty(vm.RequestedDeliveryError);
            vm.SaveCommand.Execute(null);
            Assert.Equal(1, requests.Calls);
        }
    });
}
