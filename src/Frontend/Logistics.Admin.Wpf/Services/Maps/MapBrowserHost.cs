using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Logistics.Admin.Wpf.Services.Maps;

// Shared WebView2 lifecycle/authorization for Map Test and request location selection.
public sealed class MapBrowserHost(IWebView2 browser, MapTileOptions options,
    Action<string> status, Action<string> diagnostics, Action<string> failure,
    Action<string> message) : IDisposable
{
    private readonly MapMarkerBridge _bridge = new();
    private readonly List<Action> _detach = [];
    private readonly HashSet<string> _requests = [];
    private bool _closed, _started, _failed;
    private int _responses;
    private string _requestIdentity = "Chưa có request tile.";
    public void SetSnapshot(MapRenderSnapshot snapshot) { if (!_closed) _bridge.SetSnapshot(snapshot); }
    public async Task InitializeAsync()
    {
        if (_closed || _started) return; _started = true;
        try
        {
            options.Validate();
            if (options.RequiresApiKey && string.IsNullOrWhiteSpace(options.ApiKey))
            { failure("Chưa cấu hình nền bản đồ. Kiểm tra cấu hình bản đồ trên máy."); return; }
            var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Logistics", "WebView2Map");
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
            if (_closed) return;
            await browser.EnsureCoreWebView2Async(environment);
            if (_closed) return;
            var core = browser.CoreWebView2;
            core.Settings.UserAgent = options.UserAgent; core.Settings.AreDevToolsEnabled = false;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.Image);
            EventHandler<CoreWebView2WebResourceRequestedEventArgs> authorize = (_, e) =>
            { if (!_closed && options.TryAuthorizeBrowserTileRequest(e.Request.Uri, out var uri)) e.Request.Uri = uri; };
            core.WebResourceRequested += authorize; _detach.Add(() => core.WebResourceRequested -= authorize);
            await core.CallDevToolsProtocolMethodAsync("Network.enable", "{}");
            if (_closed) return;
            Watch(core, "Network.requestWillBeSent", e =>
            {
                using var d = JsonDocument.Parse(e.ParameterObjectAsJson);
                var v = d.RootElement; var request = v.GetProperty("request");
                if (!IsTile(request.GetProperty("url").GetString() ?? "")) return;
                _requests.Add(v.GetProperty("requestId").GetString()!);
                var headers = request.GetProperty("headers");
                var identified = JsonHeader(headers, "User-Agent") == options.UserAgent;
                var originMatches = JsonHeader(headers, "Referer") == MapTileOptions.Origin + "/";
                _requestIdentity = $"UA Logistics: {(identified ? "đúng" : "chưa xác minh")} | Origin Referer: {(originMatches ? "đúng" : "chưa xác minh")} | HTTP cache mặc định";
                diagnostics(_requestIdentity);
            });
            Watch(core, "Network.loadingFinished", e =>
            { using var d = JsonDocument.Parse(e.ParameterObjectAsJson); _requests.Remove(d.RootElement.GetProperty("requestId").GetString()!); });
            Watch(core, "Network.loadingFailed", e =>
            {
                using var d = JsonDocument.Parse(e.ParameterObjectAsJson); var v = d.RootElement;
                if (!_requests.Remove(v.GetProperty("requestId").GetString()!)) return;
                var error = MapTileOptions.SafeNetworkError(v.GetProperty("errorText").GetString());
                if (error == "net::ERR_ABORTED") return;
                _failed = true; failure("Không tải được nền bản đồ. Kiểm tra kết nối rồi khôi phục.");
                core.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "tile-network-error", error }));
            });
            core.SetVirtualHostNameToFolderMapping("logistics-map.test", Path.Combine(AppContext.BaseDirectory, "MapAssets"), CoreWebView2HostResourceAccessKind.DenyCors);
            EventHandler<CoreWebView2WebResourceResponseReceivedEventArgs> response = (_, e) =>
            {
                if (_closed || !IsTile(e.Request.Uri)) return;
                diagnostics($"HTTP {e.Response.StatusCode}; {++_responses} phản hồi tile | {_requestIdentity}");
                if (e.Response.StatusCode >= 400)
                {
                    _failed = true; failure("Không tải được nền bản đồ. Không tự thử lại.");
                    core.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "tile-http-error", status = e.Response.StatusCode }));
                }
            };
            core.WebResourceResponseReceived += response; _detach.Add(() => core.WebResourceResponseReceived -= response);
            EventHandler<CoreWebView2NavigationStartingEventArgs> starting = (_, e) =>
            { if (_closed || !MapInteractionMessage.IsSource(e.Uri)) e.Cancel = true; else _bridge.SetNotReady(); };
            core.NavigationStarting += starting; _detach.Add(() => core.NavigationStarting -= starting);
            EventHandler<CoreWebView2NewWindowRequestedEventArgs> newWindow = (_, e) =>
            {
                e.Handled = true;
                if (!_closed && e.IsUserInitiated && options.Attributions.Any(a => a.Url == e.Uri))
                    Process.Start(new ProcessStartInfo(e.Uri) { UseShellExecute = true });
            };
            core.NewWindowRequested += newWindow; _detach.Add(() => core.NewWindowRequested -= newWindow);
            EventHandler<CoreWebView2NavigationCompletedEventArgs> completed = (_, e) =>
            { if (!_closed && !e.IsSuccess) failure("Không mở được bản đồ. Có thể khôi phục để thử lại."); };
            core.NavigationCompleted += completed; _detach.Add(() => core.NavigationCompleted -= completed);
            EventHandler<CoreWebView2ProcessFailedEventArgs> failed = (_, _) =>
            { if (!_closed) { _bridge.SetNotReady(); failure("Bản đồ bị gián đoạn. Khôi phục để tiếp tục; dữ liệu được giữ."); } };
            core.ProcessFailed += failed; _detach.Add(() => core.ProcessFailed -= failed);
            EventHandler<CoreWebView2WebMessageReceivedEventArgs> received = (_, e) =>
            {
                if (_closed || !MapInteractionMessage.IsSource(e.Source)) return;
                try
                {
                    using var d = JsonDocument.Parse(e.WebMessageAsJson);
                    var type = d.RootElement.GetProperty("type").GetString();
                    if (type == "ready")
                    {
                        status("Đang tải nền bản đồ…");
                        core.PostWebMessageAsJson(JsonSerializer.Serialize(new
                        { type = "configure", options = new { UrlTemplate = options.GetBrowserTileUrlTemplate(), options.Attributions, options.MaxZoom } }));
                    }
                    else if (type == "map-ready") _bridge.SetReady(json => { if (!_closed) core.PostWebMessageAsJson(json); });
                    else if (type == "tile-loaded" && !_failed) status("Đã hiển thị nền bản đồ.");
                    else if (type == "tile-error") { _failed = true; failure("Không tải được nền bản đồ. Kiểm tra mạng rồi khôi phục."); }
                    else message(e.WebMessageAsJson);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException) { }
            };
            core.WebMessageReceived += received; _detach.Add(() => core.WebMessageReceived -= received);
            core.Navigate(MapTileOptions.Origin + "/index.html");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        { if (!_closed) failure("Không khởi tạo được bản đồ. Kiểm tra kết nối, cấu hình và thành phần hiển thị bản đồ."); }
    }
    private bool IsTile(string uri) => options.IsTileRequest(uri) || options.TryAuthorizeBrowserTileRequest(uri, out _);
    private static string JsonHeader(JsonElement headers, string name)
    {
        foreach (var header in headers.EnumerateObject())
            if (header.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return header.Value.GetString() ?? "";
        return "(không có)";
    }
    private void Watch(CoreWebView2 core, string name, Action<CoreWebView2DevToolsProtocolEventReceivedEventArgs> callback)
    {
        var receiver = core.GetDevToolsProtocolEventReceiver(name);
        EventHandler<CoreWebView2DevToolsProtocolEventReceivedEventArgs> handler = (_, e) => { if (!_closed) callback(e); };
        receiver.DevToolsProtocolEventReceived += handler; _detach.Add(() => receiver.DevToolsProtocolEventReceived -= handler);
    }
    public void Dispose()
    {
        if (_closed) return; _closed = true; _bridge.SetNotReady();
        foreach (var detach in _detach) detach();
        _detach.Clear(); _requests.Clear(); browser.Dispose();
    }
}
