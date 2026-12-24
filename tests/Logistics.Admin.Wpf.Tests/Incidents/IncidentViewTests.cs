using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Incidents;
using Logistics.Contracts.Incidents;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Tests;

public sealed class IncidentViewTests
{
    [Fact]
    public void FiltersOpenWithVisibleItemsAndApplySelection() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var view = new IncidentView(new IncidentClient(), new TripClient());
        var window = new Window { Content = view, Width = 1100, Height = 700 };
        window.Show();
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var grid = (DataGrid)view.FindName("IncidentGrid");
            foreach (var name in new[] { "TypeFilter", "StatusFilter" })
            {
                var filter = (ComboBox)view.FindName(name);
                await WorkspaceChoiceFilterAssertions.OpensFromFullSurface(filter);
                var toggle = Descendants<ToggleButton>(filter).First();
                var peer = new ToggleButtonAutomationPeer(toggle);
                ((IToggleProvider)peer.GetPattern(PatternInterface.Toggle)).Toggle();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var popup = (Popup)filter.Template.FindName("PART_Popup", filter);
                Assert.True(popup.IsOpen);
                Assert.True(popup.Child.RenderSize.Height > 20, $"{name}: chiều cao danh sách {popup.Child.RenderSize.Height}");
                Assert.Contains(Descendants<TextBlock>(popup.Child), text => text.Text == (name == "TypeFilter" ? "Sự cố phương tiện" : "Đang xử lý"));
                filter.IsDropDownOpen = false;
            }
            var type = (ComboBox)view.FindName("TypeFilter");
            var result = (TextBlock)view.FindName("ResultCount");
            var empty = (TextBlock)view.FindName("EmptyState");
            Assert.Equal("1 / 1 sự cố", result.Text);
            type.SelectedIndex = 1;
            Assert.Empty(grid.Items);
            Assert.Equal(Visibility.Visible, empty.Visibility);
            Assert.Equal("0 / 1 sự cố", result.Text);
            ((ComboBoxItem)type.Items[2]).Content = "Nhãn đã đổi";
            type.SelectedIndex = 2;
            Assert.Single(grid.Items);
            Assert.Equal(Visibility.Collapsed, empty.Visibility);
            var status = (ComboBox)view.FindName("StatusFilter");
            status.SelectedIndex = 2;
            Assert.Empty(grid.Items);
            status.SelectedIndex = 1;
            Assert.Single(grid.Items);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void CreateDialogShowsLabelsRatherThanInternalChoiceValues() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var window = new IncidentCreateWindow(new IncidentClient(), new TripClient());
        window.Show();
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var filters = Descendants<ComboBox>(window).ToArray();
            var type = filters.Single(box => box.Name == "TypeChoice");
            var continuation = filters.Single(box => box.Name == "ContinuationChoice");
            Assert.Contains(Descendants<TextBlock>(type), text => text.Text == "Giao thông/chậm hành trình");
            Assert.Contains(Descendants<TextBlock>(continuation), text => text.Text == "Chưa xác định");
            foreach (var (box, expected) in new[] { (type, "Giao thông/chậm hành trình"), (continuation, "Vẫn tiếp tục được") })
            {
                box.IsDropDownOpen = true;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var popup = (Popup)box.Template.FindName("PART_Popup", box);
                var labels = Descendants<TextBlock>(popup.Child).Select(text => text.Text).ToArray();
                Assert.Contains(expected, labels);
                box.IsDropDownOpen = false;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.DoesNotContain(Descendants<TextBlock>(box), text => text.Text.StartsWith("Choice {"));
            }
            type.SelectedIndex = 2;
            continuation.SelectedIndex = 2;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal("ACCIDENT", type.SelectedValue);
            Assert.Equal("CANNOT_CONTINUE", continuation.SelectedValue);
            Assert.Contains(Descendants<TextBlock>(type), text => text.Text == "Tai nạn/va chạm");
            Assert.Contains(Descendants<TextBlock>(continuation), text => text.Text == "Hiện không thể tiếp tục");
            Assert.True(filters.Single(box => box.Name == "InjuriesChoice").IsVisible);
        }
        finally { window.Close(); }
    });

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) yield return found;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    [Fact]
    public void ListDisplaysApiDataAndAcceptUpdatesStatus() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var api = new IncidentClient();
        var view = new IncidentView(api, new TripClient());
        var window = new Window { Content = view, Width = 1100, Height = 700 };
        window.Show();
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var grid = (DataGrid)view.FindName("IncidentGrid");
            Assert.Single(grid.Items);
            grid.SelectedIndex = 0;
            var accept = (Button)view.FindName("AcceptButton");
            var resolve = (Button)view.FindName("ResolveButton");
            Assert.True(accept.IsEnabled);
            Assert.False(resolve.IsEnabled);
            accept.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(1, api.AcceptCalls);
            grid.SelectedIndex = 0;
            Assert.False(accept.IsEnabled);
            Assert.True(resolve.IsEnabled);
            var detail = ((TextBlock)view.FindName("DetailText")).Text;
            Assert.Contains("Xe hỏng", detail);
        }
        finally { window.Close(); }
    });

    private sealed class IncidentClient : IIncidentApiClient
    {
        private IncidentResponse item = new(1, 2, "TRIP-TEST", 3, "Tài xế thử", null, null, 4, "Driver",
            "VEHICLE_BREAKDOWN", "Open", "Xe hỏng", "CANNOT_CONTINUE", null, null, null, null,
            null, DateTimeOffset.UtcNow, null, 0, [], []);
        public int AcceptCalls { get; private set; }
        public Task<IReadOnlyList<IncidentResponse>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<IncidentResponse>>([item]);
        public Task<IncidentResponse> AcceptAsync(long id, IncidentTransitionRequest request, CancellationToken cancellationToken = default)
        { AcceptCalls++; item = item with { Status = "InProgress", RowVersion = 1 }; return Task.FromResult(item); }
        public Task<IncidentResponse> CreateAsync(IncidentCreateRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IncidentResponse> UpdateAsync(long id, IncidentUpdateRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IncidentResponse> ResolveAsync(long id, IncidentTransitionRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<byte[]> DownloadAsync(long id, long fileId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class TripClient : ITripApiClient
    {
        public Task<IReadOnlyList<EligibleTripRequestResponse>> EligibleRequestsAsync(CancellationToken token = default) => throw new NotSupportedException();
        public Task<TripCreatePreviewResponse> PreviewAsync(long id, CancellationToken token = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TripSummaryResponse>> ListAsync(CancellationToken token = default) => throw new NotSupportedException();
        public Task<TripDetailResponse> GetAsync(long id, CancellationToken token = default) => throw new NotSupportedException();
        public Task<TripDetailResponse> CreateAsync(CreateTripRequest input, CancellationToken token = default) => throw new NotSupportedException();
        public Task<TripDetailResponse> UpdateTimeAsync(long id, UpdateTripTimeRequest input, CancellationToken token = default) => throw new NotSupportedException();
    }
}
