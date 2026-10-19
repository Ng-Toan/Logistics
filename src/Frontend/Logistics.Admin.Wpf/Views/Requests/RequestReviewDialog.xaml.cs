using System.ComponentModel;
using System.Windows;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;

namespace Logistics.Admin.Wpf.Views.Requests;

public partial class RequestReviewDialog : Window
{
    private readonly RequestReviewDialogViewModel _vm;
    private bool _committed;
    public RequestReviewDialog(RequestReviewDialogViewModel vm)
    {InitializeComponent();DataContext=_vm=vm;vm.Succeeded+=OnSucceeded;Closed+=(_,_)=>vm.Succeeded-=OnSucceeded;}
    private void OnSucceeded(){_committed=true;DialogResult=true;}
    private void Cancel_Click(object sender,RoutedEventArgs e)=>Close();
    private void Window_Closing(object? sender,CancelEventArgs e){if(_vm.IsBusy&&!_committed)e.Cancel=true;}

    public static async Task OpenAsync(Window owner,RequestReviewCoordinator coordinator,RequestReviewTarget target,RequestReviewAction action)
    {
        if(!coordinator.TryBegin(target.Id))return;
        try
        {
            var detail=await coordinator.ReadAsync(target.Id);
            if(!owner.IsLoaded||!owner.IsVisible)return;
            if(detail.Request.RowVersion!=target.Version||detail.Request.Status!=target.Status)
            {coordinator.RequireRefresh(target.Id);MessageBox.Show(owner,"Yêu cầu đã thay đổi. Hãy Làm mới trước khi quyết định.","Cần làm mới");return;}
            var vm=new RequestReviewDialogViewModel(coordinator,target,action,detail.ReviewWarnings);
            new RequestReviewDialog(vm){Owner=owner}.ShowDialog();
        }
        catch(AuthenticationApiException e){coordinator.RequireRefresh(target.Id);if(e.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)coordinator.Deny(target.Id);if(owner.IsLoaded&&owner.IsVisible)MessageBox.Show(owner,e.StatusCode==System.Net.HttpStatusCode.NotFound?"Yêu cầu không còn truy cập được. Hãy Làm mới.":e.Message,"Không mở được thao tác");}
        catch(Exception){coordinator.RequireRefresh(target.Id);if(owner.IsLoaded&&owner.IsVisible)MessageBox.Show(owner,"Không tải được yêu cầu. Hãy Làm mới trước khi thử tiếp.","Không mở được thao tác");}
        finally{coordinator.End(target.Id);}
    }
}
