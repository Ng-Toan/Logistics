using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Contracts;
using Microsoft.Extensions.DependencyInjection;
namespace Logistics.Admin.Wpf.Views.Contracts;
public partial class ContractView : UserControl
{
 private readonly ContractListViewModel _model;
 public ContractView(){InitializeComponent();_model=App.Services.GetRequiredService<ContractListViewModel>();DataContext=_model;Loaded+=async(_,_)=>await _model.LoadAsync();}
 private async void Refresh_Click(object sender,RoutedEventArgs e)=>await _model.LoadAsync();
 private async void Previous_Click(object sender,RoutedEventArgs e){if(_model.Page>1)await _model.LoadAsync(_model.Page-1);}
 private async void Next_Click(object sender,RoutedEventArgs e){if(_model.Page*25<_model.Total)await _model.LoadAsync(_model.Page+1);}
 private bool _opening;
 private async void Open_Click(object sender,RoutedEventArgs e)
 {
  if(_opening||Rows.SelectedItem is not ContractSummary row)return;_opening=true;
  try{var model=new ContractEditorViewModel(App.Services.GetRequiredService<IContractApiClient>());await model.LoadAsync(row.Id);new ContractEditorWindow(model){Owner=Window.GetWindow(this)}.ShowDialog();await _model.LoadAsync(_model.Page);}finally{_opening=false;}
 }
 private async void Create_Click(object sender,RoutedEventArgs e)
 {
  if(_opening)return;_opening=true;try{new ContractEditorWindow(new(App.Services.GetRequiredService<IContractApiClient>())){Owner=Window.GetWindow(this)}.ShowDialog();await _model.LoadAsync();}finally{_opening=false;}
 }
}
