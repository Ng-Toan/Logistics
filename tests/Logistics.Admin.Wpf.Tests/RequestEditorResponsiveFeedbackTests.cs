using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Requests;

namespace Logistics.Admin.Wpf.Tests;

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
