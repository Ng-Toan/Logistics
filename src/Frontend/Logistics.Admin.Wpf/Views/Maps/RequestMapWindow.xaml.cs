using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Geospatial;

namespace Logistics.Admin.Wpf.Views.Maps;

public partial class RequestMapWindow : Window
{
    private readonly RequestMapViewModel _model;
    private readonly MapTileOptions _options;
    private MapBrowserHost _host;
    private bool _closed;
    public RequestMapWindow(RequestMapViewModel model, MapTileOptions options)
    {
        _model = model; _options = options; InitializeComponent(); DataContext = model;
        _host = CreateHost(); _host.SetSnapshot(model.MapSnapshot);
        model.PropertyChanged += Changed; model.Applied += Applied;
    }
    private MapBrowserHost CreateHost() => new(Browser, _options, s => SetMapStatus(s, false), _ => { },
        s => SetMapStatus(s, true), Message);
    private void SetMapStatus(string text, bool failed)
    {
        MapStatus.Text = text;
        MapStatus.Foreground = new System.Windows.Media.SolidColorBrush(
            (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(failed ? "#B42318" : "#475569"));
    }
    private async void Window_Loaded(object sender, RoutedEventArgs e) { _model.Start(); await _host.InitializeAsync(); }
    private void Changed(object? sender, PropertyChangedEventArgs e)
    { if (!_closed && e.PropertyName == nameof(RequestMapViewModel.MapSnapshot)) _host.SetSnapshot(_model.MapSnapshot); }
    private void Message(string json)
    {
        if (_closed) return;
        if (MapInteractionMessage.TryParse(MapTileOptions.Origin + "/index.html", json, out var coordinate, out var id))
        {
            if (coordinate is not null) _model.Pick(coordinate);
            else if (id.HasValue) _model.SelectedPoint = _model.Points.FirstOrDefault(p => p.ClientKey == id);
        }
        else if (MapUiActionParser.TryParse(MapTileOptions.Origin + "/index.html", json, out var action)
            && action is not null)
        {
            if (action.Action == "point-open") _model.SelectedPoint = _model.Points.FirstOrDefault(p => p.ClientKey == action.Id);
            else if (action.Action == "toggle-pick") _model.PinCommand.Execute(null);
            else if (action.Action == "escape" && _model.PickEnabled) _model.PinCommand.Execute(null);
        }
    }
    private void Candidate_Selected(object sender, SelectionChangedEventArgs e)
    { if (sender is ListBox { SelectedItem: GeocodingCandidateDto candidate }) _model.SelectCandidate(candidate); }
    private void Applied() { if (!_closed) DialogResult = true; }
    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
    private async void Recover_Click(object sender, RoutedEventArgs e)
    {
        if (_closed) return; _host.Dispose(); BrowserContainer.Children.Clear();
        Browser = new Microsoft.Web.WebView2.Wpf.WebView2(); BrowserContainer.Children.Add(Browser);
        _host = CreateHost(); _host.SetSnapshot(_model.MapSnapshot); SetMapStatus("Đang khôi phục…", false); await _host.InitializeAsync();
    }
    private void Window_Closed(object? sender, EventArgs e)
    {
        _closed = true; _model.PropertyChanged -= Changed; _model.Applied -= Applied;
        _model.Dispose(); _host.Dispose();
    }
}
