using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.ViewModels;
namespace Logistics.Admin.Wpf.Views.Trips;
public partial class TripAssignmentPanel : UserControl
{
    public event EventHandler? EditRequested;
    public event Action<long>? RelatedTripRequested;
    private void RelatedTrip_Click(object sender,RoutedEventArgs e)
    {
        if(DataContext is TripAssignmentViewModel {ShowAdmin:true} model && sender is Button {Tag:Logistics.Contracts.Trips.EvaluationResource {Kind:"Trip",Id:>0} resource}
            && resource.Id!=model.TripId && model.SelectedCandidate?.RelatedTrips.Any(r=>r.Id==resource.Id)==true)
            RelatedTripRequested?.Invoke(resource.Id);
    }
    public TripAssignmentPanel(){InitializeComponent();}
    internal void UseEmbeddedLayout(){AssignmentStatusStrip.Visibility=Visibility.Collapsed;AssignmentFooter.Visibility=Visibility.Collapsed;}
    private void Edit_Click(object sender,RoutedEventArgs e)=>EditRequested?.Invoke(this,EventArgs.Empty);
    private async void Save_Click(object sender,RoutedEventArgs e)
    {
        if(DataContext is not TripAssignmentViewModel model || !model.CanSave)return;
        if(MessageBox.Show(Window.GetWindow(this),$"Lưu phương án vừa xem trước cho {model.TripCode}?\nBắt đầu: {model.PreviewPresentation?.Start}\nHoàn tất: {model.PreviewPresentation?.Completion}\nChiếm lịch đến: {model.PreviewPresentation?.Occupied}\n\nKhông xác nhận khách đồng ý hoặc thay đổi hợp đồng.","Xác nhận lưu kế hoạch",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
        await model.SavePlanAsync();
    }
    private async void Assign_Click(object sender,RoutedEventArgs e)
    {
        if(DataContext is not TripAssignmentViewModel model || !model.CanAssign)return;
        if(MessageBox.Show(Window.GetWindow(this),model.Confirmation,"Xác nhận phân công",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
        await model.AssignAsync();
    }
}
