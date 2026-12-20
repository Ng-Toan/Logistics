using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Logistics.Admin.Wpf.ViewModels;
namespace Logistics.Admin.Wpf.Views.Quotes;
public partial class QuotationEditorWindow : Window
{
    private readonly QuotationEditorViewModel _model;
    private bool _initialFitDone;
    public QuotationEditorWindow(QuotationEditorViewModel model)
    {
        InitializeComponent(); _model = model; DataContext = model;
        // Keep the same controls in place after the first save; the bindings make them read-only.
        RequestSelectionPanel.Visibility = DefaultValidityCheckBox.Visibility = model.IsNew ? Visibility.Visible : Visibility.Collapsed;
        Closing += (_, e) => { if (model.IsBusy) e.Cancel = true; };
        Loaded += async (_, _) =>
        {
            if (_initialFitDone) return;
            _initialFitDone = true;
            await model.LoadDefaultsAsync();
            if (model.IsNew && model.SelectedRequest is null) await model.LoadRequestsAsync();
            await model.LoadPricingAsync();
            await Dispatcher.InvokeAsync(FitToContent, DispatcherPriority.Loaded);
        };
    }
    private void FitToContent()
    {
        // Never restore a window the user explicitly maximized. Saving does not call this method.
        if (!IsVisible || WindowState != WindowState.Normal) return;
        UpdateLayout();
        var workArea = SystemParameters.WorkArea;
        var maximumHeight = Math.Max(MinHeight, workArea.Height - 24);
        var chromeHeight = Math.Max(0, ActualHeight - EditorLayout.ActualHeight);
        var heightOutsideTable = EditorLayout.NaturalHeight - LinesGrid.ActualHeight;
        LinesGrid.MaxHeight = Math.Max(100, maximumHeight - chromeHeight - heightOutsideTable);
        UpdateLayout();
        Height = Math.Clamp(EditorLayout.NaturalHeight + chromeHeight, MinHeight, maximumHeight);
        Top = Math.Clamp(Top, workArea.Top + 12, Math.Max(workArea.Top + 12, workArea.Bottom - Height - 12));
        UpdateLayout();
    }
    private async void PreviewRoute_Click(object sender, RoutedEventArgs e)
    {
        await _model.PreviewRouteAsync();
        await Dispatcher.InvokeAsync(FitToContent, DispatcherPriority.Loaded);
    }
    private async Task SearchRequestsAsync()
    {
        await _model.LoadRequestsAsync();
        if (_model.Requests.Count > 0) RequestPicker.IsDropDownOpen = true;
    }
    private async void SearchRequests_Click(object sender, RoutedEventArgs e) => await SearchRequestsAsync();
    private async void RequestSearch_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        await SearchRequestsAsync();
    }
    private async void PreviousRequests_Click(object sender, RoutedEventArgs e) => await _model.PreviousRequestsAsync();
    private async void NextRequests_Click(object sender, RoutedEventArgs e) => await _model.NextRequestsAsync();
    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        var line = new QuotationEditorLine();
        _model.Lines.Add(line);
        _model.Selected = line;
        await Dispatcher.InvokeAsync(() =>
        {
            FitToContent();
            LinesGrid.ScrollIntoView(line);
            LinesGrid.BringIntoView();
        }, DispatcherPriority.Loaded);
    }
    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (_model.Selected is not { } line) return;
        _model.Lines.Remove(line);
        await Dispatcher.InvokeAsync(FitToContent, DispatcherPriority.Loaded);
    }
    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        LinesGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        LinesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        await _model.SaveAsync();
    }
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
