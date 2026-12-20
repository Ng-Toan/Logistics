using System.ComponentModel;
using System.Windows;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Quotations;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Requests;

public partial class RequestReviewDialog : Window
{
    private readonly RequestReviewDialogViewModel _vm;
    private bool _committed;
    public RequestReviewDialog(RequestReviewDialogViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
        vm.Succeeded += OnSucceeded;
        Loaded += async (_, _) =>
        {
            if (vm.IsFastTrackApprove && !vm.HasPricingPreview && !vm.IsPreviewLoading)
            {
                await vm.LoadFastTrackPreviewAsync();
            }
        };
        Closed += (_, _) =>
        {
            vm.CancelPreview();
            vm.Succeeded -= OnSucceeded;
        };
    }
    private void OnSucceeded() { _committed = true; DialogResult = true; }
    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
    private void Window_Closing(object? sender, CancelEventArgs e) { if (_vm.IsBusy && !_committed) e.Cancel = true; }

    public static async Task OpenAsync(
        Window owner,
        RequestReviewCoordinator coordinator,
        RequestReviewTarget target,
        RequestReviewAction action,
        IRegularCustomerApiClient? regularCustomerClient = null)
    {
        if (!coordinator.TryBegin(target.Id)) return;
        try
        {
            var detail = await coordinator.ReadAsync(target.Id);
            if (!owner.IsLoaded || !owner.IsVisible) return;
            if (detail.Request.RowVersion != target.Version || detail.Request.Status != target.Status)
            {
                coordinator.RequireRefresh(target.Id);
                MessageBox.Show(owner, "Yêu cầu đã thay đổi. Hãy Làm mới trước khi quyết định.", "Cần làm mới");
                return;
            }

            var resolvedTarget = target with { IsFastTrack = detail.Request.IsFastTrack };
            IReadOnlyList<RoutePricingVehicle> vehicles = [];
            if (action == RequestReviewAction.Approve && resolvedTarget.IsFastTrack)
            {
                var client = regularCustomerClient ?? TryResolveRegularCustomerClient();
                if (client is not null)
                {
                    try { vehicles = await client.GetRoutePricingVehiclesAsync(); }
                    catch (Exception) { vehicles = []; }
                }
            }

            var vm = new RequestReviewDialogViewModel(
                coordinator,
                resolvedTarget,
                action,
                detail.ReviewWarnings,
                vehicles,
                detail.Request.PricingVehicleTypeId);
            new RequestReviewDialog(vm) { Owner = owner }.ShowDialog();
        }
        catch (AuthenticationApiException e)
        {
            coordinator.RequireRefresh(target.Id);
            if (e.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden) coordinator.Deny(target.Id);
            if (owner.IsLoaded && owner.IsVisible) MessageBox.Show(owner, e.StatusCode == System.Net.HttpStatusCode.NotFound ? "Yêu cầu không còn truy cập được. Hãy Làm mới." : e.Message, "Không mở được thao tác");
        }
        catch (Exception)
        {
            coordinator.RequireRefresh(target.Id);
            if (owner.IsLoaded && owner.IsVisible) MessageBox.Show(owner, "Không tải được yêu cầu. Hãy Làm mới trước khi thử tiếp.", "Không mở được thao tác");
        }
        finally { coordinator.End(target.Id); }
    }

    private static IRegularCustomerApiClient? TryResolveRegularCustomerClient()
    {
        try
        {
            return Application.Current is App ? App.Services.GetService<IRegularCustomerApiClient>() : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
