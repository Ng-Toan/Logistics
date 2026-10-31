using System.Windows.Controls;

namespace Logistics.Admin.Wpf.Views.Quotes
{
    public partial class QuoteView : UserControl
    {
        private bool _openingRevision;
        private async void Resend_Click(object sender, System.Windows.RoutedEventArgs e)
        {
            if (DataContext is not Logistics.Admin.Wpf.ViewModels.QuotationListViewModel model || !model.CanResend) return;
            if (System.Windows.MessageBox.Show(System.Windows.Window.GetWindow(this),
                "Email có thể đã được gửi. Gửi lại có thể tạo email trùng; token và thời hạn không đổi. Bạn xác nhận gửi lại?",
                "Gửi lại báo giá", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning) == System.Windows.MessageBoxResult.Yes)
                await model.DispatchAsync(true, true);
        }
        public QuoteView() : this(Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<Logistics.Admin.Wpf.ViewModels.QuotationListViewModel>(App.Services)) { }
        public QuoteView(Logistics.Admin.Wpf.ViewModels.QuotationListViewModel model)
        {
            InitializeComponent();
            DataContext = model;
            Loaded += async (_, _) => await model.LoadAsync();
        }
        private async void Edit_Click(object sender, System.Windows.RoutedEventArgs e)
        {
            if (DataContext is not Logistics.Admin.Wpf.ViewModels.QuotationListViewModel model
                || model.IsBusy || model.Detail is not { } detail) return;
            if (detail.Quotation.Status != "Draft")
            {
                return;
            }
            var api = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
                .GetRequiredService<Logistics.Admin.Wpf.Services.IQuotationApiClient>(App.Services);
            var editor = new Logistics.Admin.Wpf.ViewModels.QuotationEditorViewModel(api, detail);
            new QuotationEditorWindow(editor) { Owner = System.Windows.Window.GetWindow(this) }.ShowDialog();
            if (editor.Saved) await model.LoadAsync();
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
        private async void Revision_Click(object sender, System.Windows.RoutedEventArgs e)
        {
            if (DataContext is not Logistics.Admin.Wpf.ViewModels.QuotationListViewModel model
                || model.IsBusy || _openingRevision || model.Detail is not { } detail) return;
            _openingRevision = true;
            try
            {
            var api = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
                .GetRequiredService<Logistics.Admin.Wpf.Services.IQuotationApiClient>(App.Services);
            Logistics.Contracts.Quotations.QuotationRevisionContext context;
            try { context = await api.GetRevisionContextAsync(detail.Quotation.Id); }
            catch (System.Exception error) when (error is Logistics.Admin.Wpf.Services.AuthenticationApiException
                or System.Net.Http.HttpRequestException or System.Threading.Tasks.TaskCanceledException or System.Text.Json.JsonException or System.NotSupportedException)
            {
                System.Windows.MessageBox.Show(System.Windows.Window.GetWindow(this), error.Message, "Không mở được bản chỉnh sửa");
                return;
            }
            if (!context.CanRevise)
            {
                System.Windows.MessageBox.Show(System.Windows.Window.GetWindow(this), context.Notice, "Không thể tạo bản chỉnh sửa");
                return;
            }
            var editor = Logistics.Admin.Wpf.ViewModels.QuotationEditorViewModel.Revision(api, detail, context);
            new QuotationEditorWindow(editor) { Owner = System.Windows.Window.GetWindow(this) }.ShowDialog();
            await model.LoadAsync();
            }
            finally { _openingRevision = false; }
        }
    }
}
