using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Contracts;
using Logistics.Contracts.Quotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
namespace Logistics.Admin.Wpf.Views.Contracts;
public partial class ContractEditorWindow : Window
{
 private readonly ContractEditorViewModel _model;
 public ContractEditorWindow(ContractEditorViewModel model)
 {
  InitializeComponent();_model=model;DataContext=model;Language=System.Windows.Markup.XmlLanguage.GetLanguage("vi-VN");
  model.CancelReturnReview();Closed+=(_,_)=>model.CancelReturnReview();
  SignedHour.ItemsSource=Enumerable.Range(0,24).Select(i=>i.ToString("00"));SignedMinute.ItemsSource=Enumerable.Range(0,60).Select(i=>i.ToString("00"));
  QuotePicker.Visibility=model.Detail is null?Visibility.Visible:Visibility.Collapsed;
  Loaded+=async(_,_)=>
  {
   await model.LoadDefaultsAsync();
   await model.LoadLimitsAsync();
   if(model.Detail is null&&!_initialQuotesLoaded)
   {
    _initialQuotesLoaded=true;
    await FindQuotesAsync(openResults:false);
   }
  };
  if(model.IsStaff && model.Detail is not null) Loaded+=async(_,_)=>await model.ReadDepositAsync();
  var boundContract=model.Detail?.Contract.Id;
  model.PropertyChanged+=(_,change)=>
  {
   if(change.PropertyName!="")return;
   Confirmed.IsChecked=false; // Evidence/version changed: require a fresh human confirmation.
   if(boundContract!=model.Detail?.Contract.Id){SignedDate.SelectedDate=null;SignedHour.SelectedItem=null;SignedMinute.SelectedItem=null;boundContract=model.Detail?.Contract.Id;}
  };
  Closing+=(_,e)=>{if(model.IsBusy)e.Cancel=true;};
 }
 private bool _findingQuotes;
 private bool _initialQuotesLoaded;
 private int _quotePage=1;
 private long _quoteTotal;
 private string _quoteFilter="";
 private async Task FindQuotesAsync(int page=1,bool newSearch=false,bool openResults=true)
 {
  if(_findingQuotes)return;
  _findingQuotes=true;QuotePicker.IsEnabled=false;Quotes.IsDropDownOpen=false;
  Quotes.ItemsSource=null;_model.NewQuotationId=null;
  QuoteSearchStatus.Text="Đang tìm báo giá đã được khách hàng chấp nhận…";
  if(newSearch)_quoteFilter=QuoteSearch.Text.Trim();
  var showResults=false;
  try
  {
   var result=await App.Services.GetRequiredService<IQuotationApiClient>().GetPageAsync(new(){Status="Accepted",Search=_quoteFilter,Page=Math.Max(1,page),PageSize=25});
   Quotes.ItemsSource=result.Items;_quotePage=result.Page;_quoteTotal=result.TotalCount;
   QuoteSearchStatus.Text=result.Items.Count==0?"Không có báo giá đã được khách chấp nhận phù hợp. Kiểm tra từ khóa hoặc trạng thái báo giá.":$"Trang {_quotePage} · {_quoteTotal} báo giá phù hợp. Chọn một báo giá trong danh sách bên dưới.";
   showResults=result.Items.Count>0;
  }
  catch(Exception ex){_quotePage=1;_quoteTotal=0;QuoteSearchStatus.Text="Không tải được báo giá: "+ex.Message;}
  finally
  {
   _findingQuotes=false;QuotePicker.IsEnabled=true;
   Quotes.IsDropDownOpen=openResults&&showResults;
   PreviousQuotesButton.IsEnabled=_quotePage>1;
   NextQuotesButton.IsEnabled=(long)_quotePage*25<_quoteTotal;
  }
 }
 private async void FindQuotes_Click(object sender,RoutedEventArgs e)=>await FindQuotesAsync(newSearch:true);
 private async void PreviousQuotes_Click(object sender,RoutedEventArgs e){if(_quotePage>1)await FindQuotesAsync(_quotePage-1);}
 private async void NextQuotes_Click(object sender,RoutedEventArgs e){if((long)_quotePage*25<_quoteTotal)await FindQuotesAsync(_quotePage+1);}
 private async void QuoteSearch_KeyDown(object sender,System.Windows.Input.KeyEventArgs e)
 {if(e.Key==System.Windows.Input.Key.Enter){e.Handled=true;await FindQuotesAsync(newSearch:true);}}
 private void QuoteSelected(object sender,SelectionChangedEventArgs e){_model.NewQuotationId=(Quotes.SelectedItem as QuotationSummaryResponse)?.Id;}
 private async void Save_Click(object sender,RoutedEventArgs e){await _model.SaveAsync();if(_model.Detail is not null)QuotePicker.Visibility=Visibility.Collapsed;}
 private async void RetryPendingWrite_Click(object sender,RoutedEventArgs e)
 {
  await _model.RetryPendingWriteAsync();
  if(_model.Detail is not null)QuotePicker.Visibility=Visibility.Collapsed;
 }
 private async void Review_Click(object sender,RoutedEventArgs e)
 {
  if(sender is Button {Tag:string action})await _model.ReviewAsync(action);
 }
 private void BeginReturn_Click(object sender,RoutedEventArgs e)
 {
  if(!_model.BeginReturnReview())return;
  ReturnReviewPanel.UpdateLayout();ReturnReasonInput.Focus();Keyboard.Focus(ReturnReasonInput);
 }
 private void CancelReturn_Click(object sender,RoutedEventArgs e)=>_model.CancelReturnReview();
 private async void Export_Click(object sender,RoutedEventArgs e)=>await _model.ActionAsync("export");
 private async void Revision_Click(object sender,RoutedEventArgs e){if(MessageBox.Show(this,"Bản chờ ký hiện tại sẽ ngừng sử dụng. Tạo nháp mới giữ nguyên giá?","Thay phiên bản",MessageBoxButton.YesNo)==MessageBoxResult.Yes)await _model.ActionAsync("revisions");}
 private bool _openingPriceRevision;
 private async void PriceRevision_Click(object sender,RoutedEventArgs e)
 {
  if(_openingPriceRevision||!_model.CanPending||_model.Detail is not {} detail)return;
  _openingPriceRevision=true;
  try
  {
   var quotes=App.Services.GetRequiredService<IQuotationApiClient>();
   var source=await quotes.GetByIdAsync(detail.Contract.QuotationId);var context=await quotes.GetRevisionContextAsync(source.Quotation.Id);
   var model=QuotationEditorViewModel.Revision(quotes,source,context);
   new Logistics.Admin.Wpf.Views.Quotes.QuotationEditorWindow(model){Owner=this}.ShowDialog();
   if(model.Saved)await _model.LoadAsync(detail.Contract.Id);
  }
  catch(Exception ex){MessageBox.Show(this,ex.Message,"Không mở được báo giá chỉnh sửa");}
  finally{_openingPriceRevision=false;}
 }
 private async void Reject_Click(object sender,RoutedEventArgs e)=>await _model.RejectAsync();
 private async void Resend_Click(object sender,RoutedEventArgs e){if(MessageBox.Show(this,"Email có thể đã được gửi. Gửi lại có thể tạo email trùng, không thay bản ký hoặc gia hạn cọc. Tiếp tục?","Gửi lại",MessageBoxButton.YesNo,MessageBoxImage.Warning)==MessageBoxResult.Yes)await _model.ActionAsync("resend",true);}
 private async void Reload_Click(object sender,RoutedEventArgs e){if(_model.Detail is {} d)await _model.LoadAsync(d.Contract.Id);await _model.LoadLimitsAsync();if(_model.IsStaff)await _model.ReadDepositAsync();}
 private async void Deposit_Click(object sender,RoutedEventArgs e)=>await _model.ReadDepositAsync();
 private async void CheckDeposit_Click(object sender,RoutedEventArgs e)=>await _model.CheckDepositAsync();
 private async void Sign_Click(object sender,RoutedEventArgs e)
 {
  if(SignedDate.SelectedDate is not {} date||SignedHour.SelectedItem is not string hour||SignedMinute.SelectedItem is not string minute){MessageBox.Show(this,"Chọn đủ ngày và giờ hoàn tất ký thực tế.","Ghi nhận ký");return;}
  var local=DateTime.SpecifyKind(date.Date.AddHours(int.Parse(hour,CultureInfo.InvariantCulture)).AddMinutes(int.Parse(minute,CultureInfo.InvariantCulture)),DateTimeKind.Unspecified);
  await _model.SignAsync(new(local,TimeSpan.FromHours(7)),Confirmed.IsChecked==true);
 }
 private async void Upload_Click(object sender,RoutedEventArgs e)
 {
  if(!_model.CanUpload||_model.Limits is not {} limits)return;
  var dialog=new OpenFileDialog{Filter="Bằng chứng ký|*.pdf;*.jpg;*.jpeg;*.png",Multiselect=true};if(dialog.ShowDialog(this)!=true)return;
  try
  {
   var selected=dialog.FileNames.Select(path=>new FileInfo(path)).ToArray();var existing=_model.Files.Where(f=>f.Purpose=="SIGNED_EVIDENCE").ToArray();
   if(existing.Length+selected.Length>limits.MaxFiles||selected.Any(f=>f.Length<=0||f.Length>limits.MaxFileBytes)||existing.Sum(f=>f.ByteLength)+selected.Sum(f=>f.Length)>limits.MaxTotalBytes)
   {MessageBox.Show(this,_model.EvidenceHint,"Bộ file vượt giới hạn");return;}
   foreach(var info in selected)
   {
    if(!_model.CanUpload)break;var before=_model.Files.Count;
    var mime=info.Extension.ToLowerInvariant() switch{".pdf"=>"application/pdf",".png"=>"image/png",_=>"image/jpeg"};
    await _model.UploadAsync(info.Name,mime,await File.ReadAllBytesAsync(info.FullName));
    if(_model.Files.Count<=before)break; // Stop on error; keep already saved files and the error message.
   }
  }
  catch(Exception ex){MessageBox.Show(this,ex.Message,"Không đọc được file");}
 }
 private async void Download_Click(object sender,RoutedEventArgs e)
 {
  if(!_model.CanDownloadDocument||_model.SelectedDocument is not {} file)return;
  var dialog=new SaveFileDialog{FileName=file.Name,Filter="Tài liệu|*.*"};if(dialog.ShowDialog(this)!=true)return;
  try{await File.WriteAllBytesAsync(dialog.FileName,await _model.DownloadAsync(file));}catch(Exception ex){MessageBox.Show(this,ex.Message,"Không tải được file");}
 }
 private void DocumentGrid_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
 {
  if (e.Delta == 0)
   return;

  var grid = (DataGrid)sender;
  if (grid.Template?.FindName("DG_ScrollViewer", grid) is ScrollViewer gridScroll)
  {
   var canScroll = e.Delta > 0
    ? gridScroll.VerticalOffset > 0
    : gridScroll.VerticalOffset < gridScroll.ScrollableHeight;
   if (canScroll)
    return;
  }

  e.Handled = true;
  FormScrollViewer.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
  {
   RoutedEvent = Mouse.MouseWheelEvent
  });
 }
 private void DocumentSelectionChanged(object sender,SelectionChangedEventArgs e)
 {
  if(_model is null)return;
  if(e.AddedItems.Count>0)
  {
   if(ReferenceEquals(sender,FilesGrid)){if(ExportedFilesGrid is not null)ExportedFilesGrid.SelectedItem=null;}
   else if(FilesGrid is not null)FilesGrid.SelectedItem=null;
  }
  _model.SelectedDocument=(FilesGrid?.SelectedItem??ExportedFilesGrid?.SelectedItem) as ContractFileInfo;
 }
 private async void Delete_Click(object sender,RoutedEventArgs e){if(_model.CanDeleteEvidence&&_model.SelectedDocument is {} file)await _model.DeleteAsync(file.Id);}
 private async Task Move(int delta)
 {
  if(delta is not (-1 or 1)||delta<0&&!_model.CanMoveEvidenceUp||delta>0&&!_model.CanMoveEvidenceDown||_model.SelectedDocument is not {Purpose:"SIGNED_EVIDENCE"} file)return;
  var ids=_model.Files.Where(f=>f.Purpose=="SIGNED_EVIDENCE").OrderBy(f=>f.Position).Select(f=>f.Id).ToList();var i=ids.IndexOf(file.Id);var target=i+delta;if(i<0||target<0||target>=ids.Count)return;(ids[i],ids[target])=(ids[target],ids[i]);await _model.ReorderAsync(ids);
  FilesGrid.SelectedItem=_model.EvidenceFiles.FirstOrDefault(f=>f.Id==file.Id);
 }
 private async void Up_Click(object sender,RoutedEventArgs e)=>await Move(-1);
 private async void Down_Click(object sender,RoutedEventArgs e)=>await Move(1);
 private void Close_Click(object sender,RoutedEventArgs e){if(!_model.IsBusy)Close();}
}
