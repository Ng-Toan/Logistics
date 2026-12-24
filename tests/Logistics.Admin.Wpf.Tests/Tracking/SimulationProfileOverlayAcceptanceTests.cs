using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.Views.Tracking;
using Logistics.Contracts.Authentication;
using Logistics.Contracts.Realtime;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Logistics.Admin.Wpf.Tests;

public sealed class SimulationProfileOverlayAcceptanceTests
{
    [NativeMapFact]
    [Trait("Category", "NativeWebView2")]
    public void AdminAvatarOpensProfileAboveTheRunningSimulationMap() => TripPlanningWorkflowTests.Sta(async () =>
    {
        _ = System.Reflection.Assembly.Load("Wpf.Ui");
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Logistics.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var document = XDocument.Load(Path.Combine(directory.FullName, "src/Frontend/Logistics.Admin.Wpf/App.xaml"));
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var resources = new XElement(document.Root!.Element(presentation + "Application.Resources")!
            .Element(presentation + "ResourceDictionary")!);
        resources.SetAttributeValue(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml");
        resources.SetAttributeValue(XNamespace.Xmlns + "ui", "http://schemas.lepo.co/wpfui/2022/xaml");
        app.Resources = (ResourceDictionary)XamlReader.Parse(resources.ToString(), new ParserContext
        {
            BaseUri = new Uri("pack://application:,,,/Logistics.Admin.Wpf;component/App.xaml")
        });

        var session = new AuthenticationSession();
        session.Set(new(1, "Admin fixture", "Admin", "synthetic-test-session",
            DateTimeOffset.UtcNow.AddHours(1), null, null, false));
        var view = new SimulationMonitoringView(new SimulationClient(), session,
            new MapTileOptions("https://tiles.example.invalid/{z}/{x}/{y}.png", "Logistics-Acceptance-fixture",
                "Synthetic tiles", "https://example.invalid", 18));
        var window = new MainWindow(new AuthClient(), session)
        {
            Width = 1280, Height = 800, ShowInTaskbar = false, ShowActivated = false
        };
        ((ContentControl)window.FindName("MainContent")).Content = view;
        var streams = new List<Stream>();
        try
        {
            window.Show();
            var browser = Descendants<WebView2CompositionControl>(view).Single();
            var tile = new RenderTargetBitmap(256, 256, 96, 96, PixelFormats.Pbgra32);
            var drawing = new DrawingVisual();
            using (var context = drawing.RenderOpen())
                context.DrawRectangle(Brushes.LightSteelBlue, null, new Rect(0, 0, 256, 256));
            tile.Render(drawing);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(tile));
            using var bytes = new MemoryStream();
            encoder.Save(bytes);
            void AttachTiles()
            {
                var core = Assert.IsType<CoreWebView2>(browser.CoreWebView2);
                core.AddWebResourceRequestedFilter("https://tiles.example.invalid/*", CoreWebView2WebResourceContext.Image);
                core.WebResourceRequested += (_, e) =>
                {
                    var stream = new MemoryStream(bytes.ToArray());
                    streams.Add(stream);
                    e.Response = core.Environment.CreateWebResourceResponse(stream, 200, "OK", "Content-Type: image/png");
                };
            }
            if (browser.CoreWebView2 != null) AttachTiles();
            else browser.CoreWebView2InitializationCompleted += (_, e) => { if (e.IsSuccess) AttachTiles(); };

            await Until(() => browser.CoreWebView2 != null);
            var core = Assert.IsType<CoreWebView2>(browser.CoreWebView2);
            var ready = false;
            for (var attempt = 0; attempt < 100 && !ready; attempt++)
            {
                ready = await core.ExecuteScriptAsync(
                    "document.querySelectorAll('.leaflet-tile-loaded').length > 0") == "true";
                if (!ready) await Task.Delay(100);
            }
            Assert.True(ready, "The synthetic simulation map must load before testing the profile overlay.");
            ((Button)window.FindName("ProfileButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();

            var overlay = (Grid)window.FindName("ProfileOverlay");
            Assert.Equal(Visibility.Visible, overlay.Visibility);
            Assert.True(browser.IsVisible);
            var root = (FrameworkElement)window.Content;
            var at = browser.TranslatePoint(new Point(browser.ActualWidth / 2, browser.ActualHeight / 2), root);
            var hit = root.InputHitTest(at) as DependencyObject;
            while (hit is Visual && hit != overlay)
                hit = VisualTreeHelper.GetParent(hit);
            Assert.Same(overlay, hit);

            var output = Environment.GetEnvironmentVariable("LOGISTICS_UI_ACCEPTANCE_OUTPUT");
            if (!string.IsNullOrWhiteSpace(output))
            {
                Directory.CreateDirectory(output);
                var capture = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                capture.Render(root);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(capture));
                using var file = File.Create(Path.Combine(output, "simulation-profile-overlay.png"));
                png.Save(file);
            }
        }
        finally
        {
            await view.StopAsync();
            window.Close();
            foreach (var stream in streams) stream.Dispose();
            app.Shutdown();
        }
    }, timeoutSeconds: 90);

    private static async Task Until(Func<bool> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(25);
        while (!condition() && DateTime.UtcNow < end)
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await Task.Delay(50);
        }
        Assert.True(condition());
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found) yield return found;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private sealed class SimulationClient : ISimulationMonitoringClient
    {
        public Task<SimulationCapability> CapabilityAsync(CancellationToken ct) => Task.FromResult(new SimulationCapability(true));
        public Task<SimulationSnapshot> SnapshotAsync(CancellationToken ct) => Task.FromResult(new SimulationSnapshot(DateTimeOffset.UtcNow, []));
        public Task<SimulationDetail> DetailAsync(long id, CancellationToken ct) => throw new NotSupportedException();
        public Task<byte[]> EvidenceAsync(long driver, long trip, long file, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class AuthClient : IAuthenticationApiClient
    {
        public Task<LoginResponse> LoginAdminAsync(LoginRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<LoginResponse> RefreshAsync(string token, string? deviceName = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<LoginResponse> ChangeTemporaryPasswordAsync(ChangePasswordRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ChangePasswordAsync(ChangePasswordRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task LogoutAsync(string token, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CurrentUserResponse> GetCurrentUserAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }
}
