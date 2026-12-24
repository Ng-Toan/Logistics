using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Contracts;

public partial class ContractView : UserControl
{
    private readonly ContractListViewModel _model;
    private bool _opening;
    private string _previousSearch = "";

    public ContractView():this(App.Services.GetRequiredService<ContractListViewModel>()){}
    public ContractView(ContractListViewModel model)
    {
        InitializeComponent();
        _model = model;
        StaffReviewColumn.Visibility = StaffReturnReasonColumn.Visibility = model.IsStaff ? Visibility.Visible : Visibility.Collapsed;
        DataContext = _model;
        Loaded += async (_, _) => await _model.LoadAsync();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await _model.LoadAsync();

    private async void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SearchAsync();
    }

    private async void Search_Click(object sender,RoutedEventArgs e)=>await SearchAsync();
    private async Task SearchAsync()
    {
        ContractSearchBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        if(_model.CanSearch)await _model.LoadAsync();
    }
    private async void Search_TextChanged(object sender,TextChangedEventArgs e)
    {
        var text = ContractSearchBox.Text;
        var cleared = !string.IsNullOrWhiteSpace(_previousSearch) && string.IsNullOrWhiteSpace(text);
        _previousSearch = text;
        if (!IsLoaded || !cleared) return;
        ContractSearchBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        await _model.LoadAsync();
    }

    private async void Status_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || sender is not ComboBox { SelectedItem: RequestStatusOption option }) return;
        _model.Status = option.Code ?? "";
        await _model.LoadAsync();
    }

    private async void Previous_Click(object sender, RoutedEventArgs e)
    {
        if (_model.CanPrevious) await _model.LoadAsync(_model.Page - 1);
    }

    private async void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_model.CanNext) await _model.LoadAsync(_model.Page + 1);
    }

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        if (_opening || !_model.CanOpenDetail || _model.Selected is not { } row) return;
        _opening = true;
        try
        {
            var editor = CreateEditor();
            await editor.LoadAsync(row.Id);
            if (Window.GetWindow(this) is not { IsVisible: true } owner) return;
            if (editor.Detail is null)
            {
                MessageBox.Show(owner, editor.Message, "Không mở được hợp đồng");
                return;
            }

            new ContractEditorWindow(editor) { Owner = owner }.ShowDialog();
            await _model.LoadAsync(_model.Page);
        }
        finally { _opening = false; }
    }

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        if (_opening || !_model.IsIdle) return;
        _opening = true;
        try
        {
            new ContractEditorWindow(CreateEditor()) { Owner = Window.GetWindow(this) }.ShowDialog();
            await _model.LoadAsync();
        }
        finally { _opening = false; }
    }

    private static ContractEditorViewModel CreateEditor() => new(
        App.Services.GetRequiredService<IContractApiClient>(),
        session: App.Services.GetRequiredService<IAuthenticationSession>());
}
