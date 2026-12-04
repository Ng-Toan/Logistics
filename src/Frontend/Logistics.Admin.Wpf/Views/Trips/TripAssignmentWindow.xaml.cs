using System.Windows;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
namespace Logistics.Admin.Wpf.Views.Trips;
public partial class TripAssignmentWindow : Window
{
    internal TripAssignmentViewModel Model {get;}
    internal TripAssignmentWindow(ITripApiClient api,long tripId,bool isAdmin)
    {
        InitializeComponent(); MaxHeight=Math.Max(560,SystemParameters.WorkArea.Height-24);
        DataContext=Model=new(api,isAdmin);
        Loaded+=async(_,_)=>await Model.SelectTripAsync(tripId); Closed+=(_,_)=>Model.Dispose();
        Workspace.EditRequested+=(_,_)=>EditTime(api);
        Workspace.RelatedTripRequested+=id=>{if(isAdmin)new TripDetailWindow(api,id,true){Owner=this}.ShowDialog();};
    }
    private async void EditTime(ITripApiClient api)
    {
        if(!Model.CanEditTime || Model.Detail is null)return;
        var editor=new TripEditorWindow(api,Model.Detail.Trip){Owner=this};editor.ShowDialog();
        if(IsLoaded&&!editor.OwnerIsClosing)await Model.ReloadAsync();
    }
}
