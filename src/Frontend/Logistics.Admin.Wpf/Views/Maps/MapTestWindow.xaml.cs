using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Navigation;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Microsoft.Web.WebView2.Wpf;
namespace Logistics.Admin.Wpf.Views.Maps;
public partial class MapTestWindow : Window
{
    private readonly MapTileOptions _options;
    private readonly MapTestViewModel _viewModel;
    private MapBrowserHost _host;
    private bool _closed;
    private EventHandler? _searchFrame;
    public MapTestWindow(MapTileOptions options, MapTestViewModel viewModel)
    {
        _options = options; _viewModel = viewModel; InitializeComponent(); DataContext = viewModel;
        _host = CreateHost(); _host.SetSnapshot(viewModel.MapSnapshot);
        _viewModel.PropertyChanged += ViewModelChanged;
    }
    private MapBrowserHost CreateHost() => new(Browser, _options, s => Status.Text = s,
        s => Diagnostics.Text = s, ShowMapFailure, HandleMessage);
    private async void Window_Loaded(object sender, RoutedEventArgs e) =>
        await Task.WhenAll(InitializeMapAsync(), _viewModel.LoadCompanyDepotAsync());

    private async Task InitializeMapAsync()
    {
        var browser = Browser;
        var host = _host;
        try
        {
            browser.ApplyTemplate();
            browser.Visibility = Visibility.Visible;
            await host.InitializeAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_closed || !ReferenceEquals(_host, host)) return;
            BrowserHost.Children.Remove(browser);
            host.Dispose();
            ShowMapFailure("Không khởi tạo được bản đồ. Có thể khôi phục để thử lại.");
        }
    }
    private async void HandleMessage(string json)
    {
        if (_closed) return;
        if (MapUiActionParser.TryParse(MapTileOptions.Origin + "/index.html", json, out var action))
        { await _viewModel.HandleMapActionAsync(action!); return; }
        if (MapInteractionMessage.TryParse(MapTileOptions.Origin + "/index.html", json, out var coordinate, out var pointId))
        {
            if (coordinate is not null) _viewModel.SelectMapPoint(coordinate);
            else if (pointId is not null && _viewModel.Points.FirstOrDefault(p => p.Id == pointId) is { } point) _viewModel.SelectedPoint = point;
        }
    }
    private static void OpenLink(string uri) => Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
    private void ViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_closed) return;
        if (e.PropertyName == nameof(MapTestViewModel.SearchRenderVersion))
        {
            if (_searchFrame is not null) System.Windows.Media.CompositionTarget.Rendering -= _searchFrame;
            var version = _viewModel.SearchRenderVersion;
            _searchFrame = (_, _) =>
            {
                if (!_closed && version == _viewModel.SearchRenderVersion && _viewModel.Candidates.Count > 0
                    && CandidateList.ItemContainerGenerator.Status != System.Windows.Controls.Primitives.GeneratorStatus.ContainersGenerated) return;
                if (!_closed) _viewModel.MarkSearchRendered(version);
                System.Windows.Media.CompositionTarget.Rendering -= _searchFrame;
                _searchFrame = null;
            };
            System.Windows.Media.CompositionTarget.Rendering += _searchFrame;
        }
        if (e.PropertyName == nameof(MapTestViewModel.MapSnapshot)) _host.SetSnapshot(_viewModel.MapSnapshot);
    }
    private void PointCard_Click(object sender, RoutedEventArgs e)
    {
        if (!_closed && sender is System.Windows.Controls.Button { DataContext: MapSessionPoint point }) _viewModel.OpenPoint(point.Id);
    }
    private void PointMenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button button && button.ContextMenu is { } menu) { menu.PlacementTarget = button; menu.IsOpen = true; }
        e.Handled = true;
    }
    private async void PointMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_closed || sender is not System.Windows.Controls.MenuItem { DataContext: MapSessionPoint point, Tag: string action }) return;
        if (action is "rename" or "delete" or "details") _viewModel.OpenPoint(point.Id, action);
        else await _viewModel.HandleMapActionAsync(new(action, Guid.NewGuid(), point.Id));
    }
    private void CancelSearch_Click(object sender, RoutedEventArgs e) => _viewModel.CancelSearchRequest();
    private void Diagnostics_Click(object sender, RoutedEventArgs e) => DiagnosticPopup.IsOpen = !DiagnosticPopup.IsOpen;
    private void Info_Click(object sender, RoutedEventArgs e) => InformationPopup.IsOpen = !InformationPopup.IsOpen;
    private void ShowMapFailure(string text) { MapFailure.Text = text; MapFailure.Visibility = Visibility.Visible; RecoverButton.Visibility = Visibility.Visible; }
    private async void RecoverMap_Click(object sender, RoutedEventArgs e)
    {
        if (_closed) return; _host.Dispose(); BrowserHost.Children.Clear(); UnregisterName("Browser");
        Browser = new WebView2CompositionControl
        {
            Name = "Browser", MinWidth = 1, MinHeight = 1, Visibility = Visibility.Collapsed
        };
        RegisterName("Browser", Browser);
        BrowserHost.Children.Add(Browser);
        _host = CreateHost(); _host.SetSnapshot(_viewModel.MapSnapshot);
        RecoverButton.Visibility = Visibility.Collapsed; MapFailure.Visibility = Visibility.Collapsed;
        await InitializeMapAsync();
    }
    private void ReportIssue_Click(object sender, RequestNavigateEventArgs e) { OpenLink(e.Uri.AbsoluteUri); e.Handled = true; }
    private void Window_Closed(object? sender, EventArgs e)
    {
        _closed = true;
        if (_searchFrame is not null) System.Windows.Media.CompositionTarget.Rendering -= _searchFrame;
        _searchFrame = null; _viewModel.PropertyChanged -= ViewModelChanged; _viewModel.Dispose(); _host.Dispose();
    }
}
