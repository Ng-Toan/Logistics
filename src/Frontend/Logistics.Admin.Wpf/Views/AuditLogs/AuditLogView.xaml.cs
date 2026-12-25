using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;

namespace Logistics.Admin.Wpf.Views.AuditLogs;

public partial class AuditLogView : UserControl
{
    public AuditLogView(IAuditLogApiClient apiClient)
        : this(new AuditLogViewModel(apiClient))
    {
    }

    public AuditLogView(AuditLogViewModel viewModel)
    {
        InitializeComponent();
        ViewModel = viewModel;
        DataContext = viewModel;
        Loaded += AuditLogView_Loaded;
        Unloaded += AuditLogView_Unloaded;
    }

    public AuditLogViewModel ViewModel { get; }

    public void Deactivate() => ViewModel.Deactivate();

    public void ClearSessionData() => ViewModel.ClearSessionData();

    private async void AuditLogView_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= AuditLogView_Loaded;
        await ViewModel.LoadAsync(targetPage: 1);
    }

    private void AuditLogView_Unloaded(object sender, RoutedEventArgs e) =>
        ViewModel.Deactivate();

    private async void Refresh_Click(object sender, RoutedEventArgs e) =>
        await ViewModel.LoadAsync();

    private async void ApplyFilter_Click(object sender, RoutedEventArgs e) =>
        await ViewModel.LoadAsync(targetPage: 1);

    private async void ResetFilter_Click(object sender, RoutedEventArgs e) =>
        await ViewModel.ResetFiltersAsync();

    private async void PrevPage_Click(object sender, RoutedEventArgs e) =>
        await ViewModel.PreviousPageAsync();

    private async void NextPage_Click(object sender, RoutedEventArgs e) =>
        await ViewModel.NextPageAsync();

    private async void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await ViewModel.LoadAsync(targetPage: 1);
        }
    }

    private async void AuditGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AuditGrid.SelectedItem is AuditLogRowItem row)
        {
            await ViewModel.SelectRowAsync(row);
        }
        else
        {
            await ViewModel.SelectRowAsync(null);
        }
    }
}
