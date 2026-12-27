using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Quotes
{
    public partial class QuotationDetailWindow : Window
    {
        private bool _openingRevision;
        private async void Resend_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not QuotationListViewModel model || !model.CanResend) return;
            if (MessageBox.Show(this,
                "Email có thể đã được gửi. Gửi lại có thể tạo email trùng; token và thời hạn không đổi. Bạn xác nhận gửi lại?",
                "Gửi lại báo giá", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                await model.DispatchAsync(true, true);
        }
        public QuotationDetailWindow(QuotationListViewModel model)
        {
            InitializeComponent();
            DataContext = model;
            model.CancelReturnReview();
            Closed += (_, _) => model.CancelReturnReview();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);
            if (_openingRevision || DataContext is QuotationListViewModel { IsBusy: true })
                e.Cancel = true;
        }

        private async void Edit_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not QuotationListViewModel model
                || !model.CanEditDetail || model.Detail is not { } detail) return;
            var api = App.Services.GetRequiredService<IQuotationApiClient>();
            var editor = new QuotationEditorViewModel(api, detail);
            new QuotationEditorWindow(editor) { Owner = this }.ShowDialog();
            if (editor.Saved) await model.LoadDetailAsync();
        }
        private async void Review_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: string action }
                && DataContext is QuotationListViewModel model)
                await model.ReviewAsync(action);
        }
        private void BeginReturn_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is QuotationListViewModel model && model.BeginReturnReview())
            {
                ReturnReviewPanel.UpdateLayout();
                ReturnReasonInput.BringIntoView();
                ReturnReasonInput.Focus();
            }
        }
        private void CancelReturn_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is QuotationListViewModel model) model.CancelReturnReview();
        }
        private async void ReloadDetail_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is QuotationListViewModel model) await model.LoadDetailAsync();
        }
        private async void RetryPendingReview_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is QuotationListViewModel model) await model.RetryPendingReviewAsync();
        }

        private async void Revision_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not QuotationListViewModel model
                || !model.CanReviseDetail || _openingRevision || model.Detail is not { } detail) return;
            var closeAfterSave = false;
            _openingRevision = true;
            try
            {
                var api = App.Services.GetRequiredService<IQuotationApiClient>();
                Logistics.Contracts.Quotations.QuotationRevisionContext context;
                try { context = await api.GetRevisionContextAsync(detail.Quotation.Id); }
                catch (System.Exception error) when (error is AuthenticationApiException
                    or System.Net.Http.HttpRequestException or System.Threading.Tasks.TaskCanceledException or System.Text.Json.JsonException or System.NotSupportedException)
                {
                    MessageBox.Show(this, error.Message, "Không mở được bản chỉnh sửa");
                    return;
                }
                if (!context.CanRevise)
                {
                    MessageBox.Show(this, context.Notice, "Không thể tạo bản chỉnh sửa");
                    return;
                }
                var editor = QuotationEditorViewModel.Revision(api, detail, context);
                new QuotationEditorWindow(editor) { Owner = this }.ShowDialog();
                if (editor.Saved) closeAfterSave = true;
            }
            finally { _openingRevision = false; }
            if (closeAfterSave) Close();
        }
    }
}
