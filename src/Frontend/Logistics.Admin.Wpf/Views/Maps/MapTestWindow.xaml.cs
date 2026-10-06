using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Navigation;
using Logistics.Admin.Wpf.Services.Maps;
using Microsoft.Web.WebView2.Core;
using Logistics.Admin.Wpf.ViewModels;
using System.ComponentModel;

namespace Logistics.Admin.Wpf.Views.Maps;

public partial class MapTestWindow : Window
{
    private readonly MapTileOptions _options;
    private readonly MapTestViewModel _viewModel;
    private readonly MapMarkerBridge _markerBridge = new();
    private readonly List<Action> _detach = [];
    private bool _closed, _started;
    private long _browserGeneration;
    private EventHandler? _searchFrame;
    private bool _failed;
    private int _responses;
    private string _requestIdentity = "Chưa có request tile.";
    private readonly HashSet<string> _tileRequestIds = new();

    public MapTestWindow(MapTileOptions options, MapTestViewModel viewModel)
    {
        options.Validate();
        _options = options;
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        _viewModel.PropertyChanged += ViewModelChanged;
        _markerBridge.SetSnapshot(viewModel.MapSnapshot);
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_closed || _started) return;
        _started = true;
        var generation = ++_browserGeneration;
        try
        {
            if (_options.RequiresApiKey && string.IsNullOrWhiteSpace(_options.ApiKey))
            {
                Status.Text = "Thiếu MapTiles:ApiKey. Điền key trong mapsettings.local.json rồi restart WPF; chưa gửi request tile.";
                ShowMapFailure("Chưa cấu hình khóa nền bản đồ. Mở Chẩn đoán để xem hướng dẫn.");
                return;
            }
            // Persistent browser profile: WebView2 owns the HTTP cache and honours provider headers.
            var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Logistics", "WebView2Map");
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
            if (_closed || generation != _browserGeneration) return;
            await Browser.EnsureCoreWebView2Async(environment);
            if (_closed || generation != _browserGeneration) return;
            var core = Browser.CoreWebView2;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.Image);
            EventHandler<CoreWebView2WebResourceRequestedEventArgs> tileAuthorizationHandler = (_, args) =>
            {
                if (!_closed && _options.TryAuthorizeBrowserTileRequest(args.Request.Uri, out var authorizedUri))
                    args.Request.Uri = authorizedUri;
            };
            core.WebResourceRequested += tileAuthorizationHandler;
            _detach.Add(() => core.WebResourceRequested -= tileAuthorizationHandler);
            core.Settings.UserAgent = _options.UserAgent;
            core.Settings.AreDevToolsEnabled = false;
            // Read network events for this provider only, including failures without an HTTP response.
            await core.CallDevToolsProtocolMethodAsync("Network.enable", "{}");
            if (_closed || generation != _browserGeneration) return;
            WatchNetwork(core, "Network.requestWillBeSent", args =>
            {
                using var data = JsonDocument.Parse(args.ParameterObjectAsJson);
                var root = data.RootElement;
                var request = root.GetProperty("request");
                if (!IsTileRequest(request.GetProperty("url").GetString() ?? "")) return;
                _tileRequestIds.Add(root.GetProperty("requestId").GetString()!);
                var headers = request.GetProperty("headers");
                var identified = JsonHeader(headers, "User-Agent") == _options.UserAgent;
                var originMatches = JsonHeader(headers, "Referer") == MapTileOptions.Origin + "/";
                _requestIdentity = $"UA Logistics: {(identified ? "đúng" : "chưa xác minh")} | Origin Referer: {(originMatches ? "đúng" : "chưa xác minh")} | HTTP cache mặc định";
                Diagnostics.Text = _requestIdentity;
            });
            WatchNetwork(core, "Network.loadingFailed", args =>
            {
                using var data = JsonDocument.Parse(args.ParameterObjectAsJson);
                var root = data.RootElement;
                if (!_tileRequestIds.Remove(root.GetProperty("requestId").GetString()!)) return;
                var error = MapTileOptions.SafeNetworkError(root.GetProperty("errorText").GetString());
                if (error == "net::ERR_ABORTED") return; // Layer removal cancels outstanding requests.
                _failed = true;
                Status.Text = $"Không tải được tile: {error}. Không có phản hồi HTTP; không tự thử lại.";
                Diagnostics.Text = _requestIdentity;
                core.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "tile-network-error", error }));
            });
            WatchNetwork(core, "Network.loadingFinished", args =>
            {
                using var data = JsonDocument.Parse(args.ParameterObjectAsJson);
                _tileRequestIds.Remove(data.RootElement.GetProperty("requestId").GetString()!);
            });
            core.SetVirtualHostNameToFolderMapping("logistics-map.test", Path.Combine(AppContext.BaseDirectory, "MapAssets"), CoreWebView2HostResourceAccessKind.DenyCors);
            core.WebMessageReceived += WebMessageReceived;
            EventHandler<CoreWebView2WebResourceResponseReceivedEventArgs> responseHandler = (_, args) =>
            {
                if (_closed || !IsTileRequest(args.Request.Uri)) return;
                _responses++;
                var status = args.Response.StatusCode;
                Diagnostics.Text = $"HTTP {status}; {_responses} phản hồi tile | {_requestIdentity}";
                if (status >= 400)
                {
                    _failed = true;
                    Status.Text = $"Không tải được tile: HTTP {status}. Provider bị chặn hoặc đang lỗi. Không tự thử lại.";
                    core.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "tile-http-error", status }));
                }
            };
            core.WebResourceResponseReceived += responseHandler; _detach.Add(() => core.WebResourceResponseReceived -= responseHandler);
            EventHandler<CoreWebView2NavigationStartingEventArgs> startingHandler = (_, args) =>
            {
                if (_closed || !IsMapSource(args.Uri)) args.Cancel = true;
                else _markerBridge.SetNotReady();
            };
            core.NavigationStarting += startingHandler; _detach.Add(() => core.NavigationStarting -= startingHandler);
            EventHandler<CoreWebView2NewWindowRequestedEventArgs> newWindowHandler = (_, args) =>
            {
                args.Handled = true;
                if (!_closed && args.IsUserInitiated && _options.Attributions.Any(item => item.Url == args.Uri)) OpenLink(args.Uri);
            };
            core.NewWindowRequested += newWindowHandler; _detach.Add(() => core.NewWindowRequested -= newWindowHandler);
            EventHandler<CoreWebView2NavigationCompletedEventArgs> completedHandler = (_, args) =>
            {
                if (!_closed && !args.IsSuccess) { Status.Text = $"Không mở được trang bản đồ: {args.WebErrorStatus}."; ShowMapFailure("Không mở được trang bản đồ. Có thể khôi phục và thử lại."); }
            };
            core.NavigationCompleted += completedHandler; _detach.Add(() => core.NavigationCompleted -= completedHandler);
            EventHandler<CoreWebView2ProcessFailedEventArgs> processFailedHandler = (_, _) =>
            {
                if (_closed) return;
                _markerBridge.SetNotReady();
                Status.Text = "WebView2 bị gián đoạn. Khôi phục bản đồ để tiếp tục; danh sách điểm vẫn được giữ.";
                ShowMapFailure("Bản đồ bị gián đoạn. Khôi phục để tiếp tục; danh sách điểm vẫn được giữ.");
            };
            core.ProcessFailed += processFailedHandler; _detach.Add(() => core.ProcessFailed -= processFailedHandler);
            core.Navigate(MapTileOptions.Origin + "/index.html");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (!_closed && generation == _browserGeneration) { Status.Text = "Không khởi tạo được Map Test / WebView2. Kiểm tra runtime, assets và cấu hình local."; ShowMapFailure("Không khởi tạo được bản đồ. Mở Chẩn đoán hoặc thử khôi phục."); }
        }
    }

    private void WatchNetwork(CoreWebView2 core, string name, Action<CoreWebView2DevToolsProtocolEventReceivedEventArgs> callback)
    {
        var receiver = core.GetDevToolsProtocolEventReceiver(name);
        EventHandler<CoreWebView2DevToolsProtocolEventReceivedEventArgs> handler = (_, args) => { if (!_closed) callback(args); };
        receiver.DevToolsProtocolEventReceived += handler;
        _detach.Add(() => receiver.DevToolsProtocolEventReceived -= handler);
    }
    private bool IsTileRequest(string uri) => _options.IsTileRequest(uri) || _options.TryAuthorizeBrowserTileRequest(uri, out _);
    private static bool IsMapSource(string source) =>
        Uri.TryCreate(source, UriKind.Absolute, out var uri)
        && uri.GetLeftPart(UriPartial.Authority) == MapTileOptions.Origin;

    private static string JsonHeader(JsonElement headers, string name)
    {
        foreach (var header in headers.EnumerateObject())
            if (header.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return header.Value.GetString() ?? "";
        return "(không có)";
    }

    private async void WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (_closed || !ReferenceEquals(sender, Browser.CoreWebView2) || !MapInteractionMessage.IsSource(args.Source)) return;
        if (MapUiActionParser.TryParse(args.Source, args.WebMessageAsJson, out var action))
        {
            await _viewModel.HandleMapActionAsync(action!);
            return;
        }
        if (MapInteractionMessage.TryParse(args.Source, args.WebMessageAsJson, out var coordinate, out var pointId))
        {
            if (coordinate is not null) _viewModel.SelectMapPoint(coordinate);
            else if (pointId is not null && _viewModel.Points.FirstOrDefault(p => p.Id == pointId) is { } point) _viewModel.SelectedPoint = point;
            return;
        }
        try
        {
            using var message = JsonDocument.Parse(args.WebMessageAsJson);
            if (message.RootElement.ValueKind != JsonValueKind.Object || !message.RootElement.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String) return; var type = typeElement.GetString();
            if (type == "ready")
            {
                Status.Text = "Đang tải tile cho vùng đang hiển thị…";
                Browser.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
                {
                    type = "configure",
                    options = new { UrlTemplate = _options.GetBrowserTileUrlTemplate(), _options.Attributions, _options.MaxZoom }
                }));
            }
            else if (type == "map-ready")
                _markerBridge.SetReady(json => Browser.CoreWebView2.PostWebMessageAsJson(json));
            else if (type == "tile-loaded" && !_failed && message.RootElement.TryGetProperty("count", out var countElement)
                && countElement.ValueKind == JsonValueKind.Number && countElement.TryGetInt32(out var count) && count >= 0)
                Status.Text = $"Đã hiển thị {count} tile | Origin: {MapTileOptions.Origin} | WebView2 {Browser.CoreWebView2.Environment.BrowserVersionString}";
            else if (type == "tile-error" && !_failed)
            {
                _failed = true;
                Status.Text = "Không tải được tile. Kiểm tra mạng/provider; lớp tile đã dừng, không tự thử lại.";
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            // Ignore malformed or unknown messages without affecting tile diagnostics.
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
        if (e.PropertyName == nameof(MapTestViewModel.MapSnapshot)) _markerBridge.SetSnapshot(_viewModel.MapSnapshot);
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
    private void RecoverMap_Click(object sender, RoutedEventArgs e)
    {
        if (_closed) return;
        _markerBridge.SetNotReady();
        foreach (var detach in _detach) detach();
        _detach.Clear();
        if (Browser.CoreWebView2 is { } core) core.WebMessageReceived -= WebMessageReceived;
        Browser.Dispose(); BrowserHost.Children.Clear();
        UnregisterName("Browser");
        Browser = new Microsoft.Web.WebView2.Wpf.WebView2 { Name = "Browser" }; RegisterName("Browser", Browser); BrowserHost.Children.Add(Browser);
        _tileRequestIds.Clear(); _failed = false; _responses = 0; _started = false;
        RecoverButton.Visibility = Visibility.Collapsed;
        MapFailure.Visibility = Visibility.Collapsed;
        _markerBridge.SetSnapshot(_viewModel.MapSnapshot);
        Window_Loaded(this, new RoutedEventArgs());
    }
    private void ReportIssue_Click(object sender, RequestNavigateEventArgs e) { OpenLink(e.Uri.AbsoluteUri); e.Handled = true; }
    private void Window_Closed(object? sender, EventArgs e)
    {
        _closed = true;
        if (_searchFrame is not null) System.Windows.Media.CompositionTarget.Rendering -= _searchFrame;
        _searchFrame = null;
        _viewModel.PropertyChanged -= ViewModelChanged;
        _markerBridge.SetNotReady();
        foreach (var detach in _detach) detach();
        _detach.Clear();
        _tileRequestIds.Clear();
        _viewModel.Dispose();
        if (Browser.CoreWebView2 is not null) Browser.CoreWebView2.WebMessageReceived -= WebMessageReceived; Browser.Dispose();
    }
}
