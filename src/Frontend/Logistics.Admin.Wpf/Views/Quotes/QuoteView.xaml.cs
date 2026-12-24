using System.Windows.Controls;

namespace Logistics.Admin.Wpf.Views.Quotes
{
    public partial class QuoteView : UserControl
    {
        public QuoteView() : this(Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<Logistics.Admin.Wpf.ViewModels.QuotationListViewModel>(App.Services)) { }
        public QuoteView(Logistics.Admin.Wpf.ViewModels.QuotationListViewModel model)
        {
            InitializeComponent();
            ReviewColumn.Visibility = model.IsReviewEnabled ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            DataContext = model;
            StaffReturnReasonColumn.Visibility = model.IsStaff ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            Loaded += async (_, _) => await model.LoadAsync();
        }
        private bool _openingDetail;
        private string _previousSearch = "";

        private async void Search_TextChanged(object sender, TextChangedEventArgs e)
        {
            var text = QuoteSearchBox.Text;
            var cleared = !string.IsNullOrWhiteSpace(_previousSearch) && string.IsNullOrWhiteSpace(text);
            _previousSearch = text;
            if (!IsLoaded || !cleared || DataContext is not Logistics.Admin.Wpf.ViewModels.QuotationListViewModel model) return;
            QuoteSearchBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            await model.ApplyStatusFilterAsync();
        }

        private async void Open_Click(object sender, System.Windows.RoutedEventArgs e)
        {
            if (_openingDetail || DataContext is not Logistics.Admin.Wpf.ViewModels.QuotationListViewModel model
                || model.IsBusy || model.Selected is null) return;

            _openingDetail = true;
            try
            {
                await model.LoadDetailAsync();
                if (model.Detail is null || System.Windows.Window.GetWindow(this) is not { IsVisible: true } owner)
                    return;

                new QuotationDetailWindow(model) { Owner = owner }.ShowDialog();
                await model.ReloadPageAsync();
            }
            finally { _openingDetail = false; }
        }

        private void Search_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key != System.Windows.Input.Key.Enter) return;
            e.Handled = true;
            if (DataContext is Logistics.Admin.Wpf.ViewModels.QuotationListViewModel model && model.SearchCommand.CanExecute(null))
                model.SearchCommand.Execute(null);
        }

        private async void Status_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded || sender is not ComboBox { SelectedItem: Logistics.Admin.Wpf.ViewModels.RequestStatusOption option }
                || DataContext is not Logistics.Admin.Wpf.ViewModels.QuotationListViewModel model) return;
            model.Status = option.Code ?? "";
            await model.ApplyStatusFilterAsync();
        }

        private async void Create_Click(object sender, System.Windows.RoutedEventArgs e)
        {
            if (DataContext is not Logistics.Admin.Wpf.ViewModels.QuotationListViewModel model || model.IsBusy) return;
            var api = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
                .GetRequiredService<Logistics.Admin.Wpf.Services.IQuotationApiClient>(App.Services);
            var editor = new Logistics.Admin.Wpf.ViewModels.QuotationEditorViewModel(api);
            new QuotationEditorWindow(editor) { Owner = System.Windows.Window.GetWindow(this) }.ShowDialog();
            await model.LoadAsync();
        }
    }
}
