using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.ViewModels;
namespace Logistics.Admin.Wpf.Views.Quotes;
public partial class QuotationEditorWindow : Window
{
    private readonly QuotationEditorViewModel _model;
    public QuotationEditorWindow(QuotationEditorViewModel model)
    {
        InitializeComponent(); _model = model; DataContext = model;
        Closing += (_, e) => { if (model.IsBusy) e.Cancel = true; };
        Loaded += async (_, _) =>
        {
            if (model.IsNew && model.SelectedRequest is null) await model.LoadRequestsAsync();
            await model.LoadPricingAsync();
        };
    }
    private async void PreviewRoute_Click(object sender, RoutedEventArgs e) => await _model.PreviewRouteAsync();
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
    private void Add_Click(object sender, RoutedEventArgs e)
    {
        var line = new QuotationEditorLine();
        _model.Lines.Add(line);
        _model.Selected = line;
        LinesGrid.ScrollIntoView(line);
    }
    private void Remove_Click(object sender, RoutedEventArgs e)
    { if (_model.Selected is { } line) _model.Lines.Remove(line); }
    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        LinesGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        LinesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        await _model.SaveAsync();
    }
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
