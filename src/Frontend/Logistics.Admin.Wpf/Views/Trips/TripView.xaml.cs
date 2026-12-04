using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Trips;

public partial class TripView : UserControl
{
    private readonly ITripApiClient api;
    internal TripListViewModel Model { get; }
    private bool editorOpen;
    internal Func<Logistics.Contracts.Trips.TripSummaryResponse?,TripEditorWindow>? EditorFactory { get; set; }
    public TripView() : this(App.Services.GetRequiredService<ITripApiClient>(),
        string.Equals(App.Services.GetRequiredService<IAuthenticationSession>().Role,"Admin",StringComparison.OrdinalIgnoreCase)) { }
    internal TripView(ITripApiClient api) : this(api,true) { }
    internal TripView(ITripApiClient api,bool isAdmin)
    {
        InitializeComponent(); this.api=api; DataContext=Model=new(api,isAdmin);
        Loaded+=async(_,_)=>await Model.ReloadAsync(); Unloaded+=(_,_)=>Model.CancelLoading();
    }
    private async void Create_Click(object sender,RoutedEventArgs e)
    {
        if(!Model.CanCreate)return;
        await EditTripAsync(null);
    }
    private async void Edit_Click(object sender,RoutedEventArgs e)
    {
        if(!Model.CanEdit)return;
        await EditTripAsync(Model.Selected!.Source);
    }
    private async Task EditTripAsync(Logistics.Contracts.Trips.TripSummaryResponse? editing)
    {
        if(editorOpen)return;editorOpen=true;
        try
        {
            var editor=EditorFactory?.Invoke(editing)??new TripEditorWindow(api,editing);
            editor.Owner=Window.GetWindow(this);editor.ShowDialog();
            if(!IsLoaded||editor.OwnerIsClosing)return;
            await Model.ReloadAsync();
            if(editor.ResultTrip is {} saved&&IsLoaded)Model.Selected=Model.Trips.FirstOrDefault(t=>t.Source.Id==saved.Id);
        }
        finally{editorOpen=false;}
    }
    private async void Assign_Click(object sender,RoutedEventArgs e)
    {
        if(!Model.CanAssign)return;
        new TripAssignmentWindow(api,Model.Selected!.Source.Id,Model.IsAdmin){Owner=Window.GetWindow(this)}.ShowDialog();
        await Model.ReloadAsync();
    }
    private async void Detail_Click(object sender,RoutedEventArgs e)
    {
        if(!Model.CanOpen)return;
        new TripDetailWindow(api,Model.Selected!.Source.Id,Model.IsAdmin){Owner=Window.GetWindow(this)}.ShowDialog();
        await Model.ReloadAsync();
    }
    private void Copy_Click(object sender,RoutedEventArgs e)
    { if(Model.Selected is { } row) Clipboard.SetText(row.TripCode); }
}
public sealed class TripStatusFilterConverter : IValueConverter
{
    public object Convert(object value,Type targetType,object parameter,CultureInfo culture)=>string.Equals(value?.ToString()??"",parameter?.ToString()??"",StringComparison.Ordinal);
    public object ConvertBack(object value,Type targetType,object parameter,CultureInfo culture)=>value is true ? parameter?.ToString()??"" : Binding.DoNothing;
}
