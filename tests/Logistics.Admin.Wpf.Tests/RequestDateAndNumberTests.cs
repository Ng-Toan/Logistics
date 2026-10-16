using System.Globalization;
using System.Windows.Controls;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Requests;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Tests;

public sealed partial class TransportRequestEditorValidationTests
{
    private sealed class EditorClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 10, 16, 3, 0, 0, TimeSpan.Zero); // 10:00 Vietnam
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void Calendar_PastDayButtonsAreDisabledIncludingOldDraftDate() => OnSta(() =>
    {
        var clock = new EditorClock(); // Vietnam 16/10/2026 10:00
        var picker = new RequestDateTimePicker { Clock = clock, Text = "2026-10-15 08:00" };
        var style = (System.Windows.Style)picker.Resources["RequestCalendarDayStyle"];
        var yesterday = new System.Windows.Controls.Primitives.CalendarDayButton
            { DataContext = new DateTime(2026, 10, 15), Style = style };
        var today = new System.Windows.Controls.Primitives.CalendarDayButton
            { DataContext = new DateTime(2026, 10, 16), Style = style };
        var tomorrow = new System.Windows.Controls.Primitives.CalendarDayButton
            { DataContext = new DateTime(2026, 10, 17), Style = style };
        Assert.False(yesterday.IsEnabled);
        Assert.True(today.IsEnabled); Assert.True(tomorrow.IsEnabled);
        Assert.Equal("2026-10-15 08:00", picker.Text);
        clock.Now = clock.Now.AddDays(1);
        picker.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.FrameworkElement.LoadedEvent));
        Assert.False(today.IsEnabled);
        Assert.True(tomorrow.IsEnabled);
        Assert.Equal("2026-10-15 08:00", picker.Text);
    });

    [Theory]
    [InlineData("2026-10-15 23:59", false)]
    [InlineData("2026-10-16 09:59", false)]
    [InlineData("2026-10-16 10:01", true)]
    [InlineData("2026-10-17 00:00", true)]
    [InlineData("", true)]
    public void Save_RechecksVietnamTime(string text, bool valid) => OnSta(() =>
    {
        var requests = new Requests(); var vm = Editor(requests);
        vm.RequestedPickupText = text;
        vm.SaveCommand.Execute(null);
        Assert.Equal(valid ? 1 : 0, requests.Calls);
        Assert.Equal(text, vm.RequestedPickupText);
        Assert.Equal(valid, string.IsNullOrEmpty(vm.RequestedPickupError));
    });

    [Fact]
    public void TimePassingAfterOpening_IsRecheckedForSaveAndSubmit() => OnSta(() =>
    {
        var clock = new EditorClock(); var requests = new Requests();
        var vm = new TransportRequestEditorViewModel(requests, new Customers(), clock);
        vm.InitializeAsync(null, default).GetAwaiter().GetResult(); vm.SelectedCustomerId = 1;
        vm.RequestedDeliveryText = "2026-10-16 10:01";
        clock.Now = clock.Now.AddMinutes(2);
        vm.SaveCommand.Execute(null); vm.SubmitCommand.Execute(null);
        Assert.Equal(0, requests.Calls);
        Assert.Contains("đã qua", vm.RequestedDeliveryError);
    });

    [Fact]
    public void OldDraft_IsNotChangedOnOpenButMustBeCorrectedToSave() => OnSta(() =>
    {
        var at = DateTimeOffset.Parse("2026-10-15T01:00:00Z");
        var detail = Reply(new CreateTransportRequestDraftRequest { CustomerId = 1 })
            with { RequestedPickupAt = at };
        var requests = new Requests { DetailResponse = _ => Task.FromResult(detail) };
        var vm = new TransportRequestEditorViewModel(requests, new Customers(), new EditorClock());
        vm.InitializeAsync(1, default).GetAwaiter().GetResult();
        Assert.Equal("2026-10-15 08:00", vm.RequestedPickupText);
        Assert.Contains("đã qua", vm.StatusMessage);
        vm.SaveCommand.Execute(null);
        Assert.Contains("đã qua", vm.RequestedPickupError);
        Assert.Equal("2026-10-15 08:00", vm.RequestedPickupText);
        Assert.Null(vm.LastPersistedResult);
    });

    [Fact]
    public void Picker_DoesNotInventTime_AndPreservesOldDraft() => OnSta(() =>
    {
        var picker = new RequestDateTimePicker { Clock = new EditorClock() };
        var date = (DatePicker)picker.FindName("DatePart");
        var hour = (ComboBox)picker.FindName("HourPart");
        var minute = (ComboBox)picker.FindName("MinutePart");
        Assert.Empty(picker.Text); Assert.Null(date.SelectedDate);
        Assert.Null(hour.SelectedItem); Assert.Null(minute.SelectedItem);
        picker.Text = "2026-10-15 08:12";
        Assert.Equal("2026-10-15 08:12", picker.Text);
        Assert.Equal(new DateTime(2026, 10, 15), date.SelectedDate);
        Assert.Equal("15/10/2026", date.Text);
        Assert.Equal("08", hour.SelectedItem); Assert.Equal("12", minute.SelectedItem);
        date.SelectedDate = new DateTime(2026, 10, 17);
        Assert.Equal("2026-10-17 08:12", picker.Text);
        Assert.True(date.BlackoutDates.Contains(new DateTime(2026, 10, 15)));
        picker.Text = "";
        date.SelectedDate = new DateTime(2026, 10, 17);
        Assert.Contains("--:--", picker.Text); // date alone is not silently midnight
        hour.SelectedItem = "23"; minute.SelectedItem = "05";
        Assert.Equal("2026-10-17 23:05", picker.Text);
        picker.Measure(new System.Windows.Size(320, double.PositiveInfinity));
        picker.Arrange(new System.Windows.Rect(0, 0, 320, picker.DesiredSize.Height));
        Assert.True(picker.DesiredSize.Width <= 320);
    });

    [Theory]
    [InlineData("100.000", "100")]
    [InlineData("50.500", "50.5")]
    [InlineData("0.025", "0.025")]
    [InlineData("0.02501", "0.02501")]
    public void NumberFormatting_PreservesExactValue(string input, string expected)
    {
        var number = decimal.Parse(input, CultureInfo.InvariantCulture);
        Assert.Equal(expected, RequestNumberDisplay.Format(number));
        Assert.Equal(number, decimal.Parse(RequestNumberDisplay.Format(number), CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ReopenAndSave_KeepsQuantityWeightVolumeAndMoney() => OnSta(() =>
    {
        TransportRequestDetailResponse? persisted = null;
        var requests = new Requests { CreateResponse = input =>
        {
            persisted = Reply(input); return Task.FromResult(persisted);
        } };
        var vm = Editor(requests); Fill(vm);
        var lot = vm.CargoLots[0];
        lot.QuantityText = "50.500"; lot.WeightKgText = "100.000";
        lot.VolumeM3Text = "0.025"; lot.DeclaredValueText = "123456.78";
        vm.SaveCommand.Execute(null);
        Assert.NotNull(persisted);
        requests.DetailResponse = _ => Task.FromResult(persisted);
        UpdateTransportRequestDraftRequest? captured = null;
        requests.UpdateResponse = (_, input) => { captured = input; return Task.FromResult(Reply(input)); };
        var reopened = new TransportRequestEditorViewModel(requests, new Customers(), new EditorClock());
        reopened.InitializeAsync(1, default).GetAwaiter().GetResult();
        var opened = reopened.CargoLots.Single(l => l.WeightKgText == "100");
        Assert.Equal("50.5", opened.QuantityText); Assert.Equal("0.025", opened.VolumeM3Text);
        reopened.SaveCommand.Execute(null);
        Assert.NotNull(captured);
        var saved = captured.CargoLots.Single(l => l.WeightKg == 100m);
        Assert.Equal(50.500m, saved.Quantity);
        Assert.Equal(0.025m, saved.VolumeM3);
        Assert.Equal(123456.78m, saved.DeclaredValue);
    });

    [Fact]
    public void UnchangedTimeDisplay_DoesNotTruncateStoredSeconds() => OnSta(() =>
    {
        var at = DateTimeOffset.Parse("2026-10-20T01:00:59.123Z");
        var detail = Reply(new CreateTransportRequestDraftRequest { CustomerId = 1 })
            with { RequestedPickupAt = at, RequestedDeliveryAt = at.AddHours(1) };
        UpdateTransportRequestDraftRequest? captured = null;
        var requests = new Requests
        {
            DetailResponse = _ => Task.FromResult(detail),
            UpdateResponse = (_, input) => { captured = input; return Task.FromResult(Reply(input)); }
        };
        var vm = new TransportRequestEditorViewModel(requests, new Customers(), new EditorClock());
        vm.InitializeAsync(1, default).GetAwaiter().GetResult();
        Assert.Equal("2026-10-20 08:00", vm.RequestedPickupText);
        vm.SaveCommand.Execute(null);
        Assert.NotNull(captured);
        Assert.Equal(at, captured.RequestedPickupAt);
        Assert.Equal(at.AddHours(1), captured.RequestedDeliveryAt);
    });
}
