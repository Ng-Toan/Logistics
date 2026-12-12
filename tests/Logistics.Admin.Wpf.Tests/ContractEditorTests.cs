using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Contracts;
using Logistics.Contracts.Contracts;
namespace Logistics.Admin.Wpf.Tests;

[CollectionDefinition("Contract editor window", DisableParallelization = true)]
public sealed class ContractEditorWindowCollection
{
}

[Collection("Contract editor window")]
public sealed class ContractEditorTests
{
 [Theory]
 [InlineData("CustomerAddress")] [InlineData("CustomerRepresentative")] [InlineData("CustomerTitle")]
 [InlineData("IssuerName")] [InlineData("IssuerAddress")] [InlineData("IssuerRepresentative")]
 [InlineData("IssuerTitle")] [InlineData("LegalTerms")] [InlineData("Notes")]
 [InlineData("IssuerTaxCode")] [InlineData("IssuerPhone")]
 public async Task Invalid_contract_fields_have_inline_errors_and_are_not_sent(string field)
 {
  var api=new Client();var vm=new ContractEditorViewModel(api){NewQuotationId=1};
  var property=typeof(ContractEditorViewModel).GetProperty(field)!;
  property.SetValue(vm,"123123");
  Assert.NotEmpty(vm[field]);await vm.SaveAsync();
  Assert.Equal(0,api.Writes);Assert.Equal("123123",property.GetValue(vm));Assert.Contains("Terms."+field,vm.Message);
 }
 [Fact]public async Task Valid_phone_and_branch_tax_are_normalized_before_sending_without_version()
 {
  var api=new Client();var vm=new ContractEditorViewModel(api){NewQuotationId=1,IssuerName="Công ty 3M",IssuerPhone=" +84901234567 ",IssuerTaxCode="1234567890-001",Notes="Giao 2 đợt"};
  Assert.Empty(vm[nameof(vm.IssuerPhone)]);Assert.Empty(vm[nameof(vm.IssuerTaxCode)]);
  await vm.SaveAsync();var input=Assert.IsType<CreateContractInput>(api.Input);
  Assert.Equal("0901234567",input.Terms.IssuerPhone);Assert.Equal("1234567890001",input.Terms.IssuerTaxCode);Assert.Empty(input.Terms.LegalTermsVersion);
 }
 [Fact]public void Contract_form_shows_field_error_and_clears_it_after_correction()
 {
  Exception? failure=null;
  var thread=new Thread(()=>
  {
   ContractEditorWindow? window=null;
   try
   {
    var vm=new ContractEditorViewModel(new Client());vm.LoadAsync(1).GetAwaiter().GetResult();window=new(vm){Opacity=0,ShowInTaskbar=false};
    window.Show();window.UpdateLayout();Dispatcher.CurrentDispatcher.Invoke(()=>{},DispatcherPriority.ContextIdle);
    var input=Assert.IsType<TextBox>(window.FindName("IssuerNameInput"));
    var error=Assert.IsType<StackPanel>(input.Parent).Children.OfType<TextBlock>().Last();
    void Bind(){input.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();Dispatcher.CurrentDispatcher.Invoke(()=>{},DispatcherPriority.ContextIdle);}
    vm.ActionAsync("export").GetAwaiter().GetResult();Dispatcher.CurrentDispatcher.Invoke(()=>{},DispatcherPriority.ContextIdle);
    Assert.True(Validation.GetHasError(input));Assert.Contains("Vui lòng nhập",error.Text);
    input.Text="123123";Bind();
    Assert.Equal("123123",vm.IssuerName);Assert.True(Validation.GetHasError(input));Assert.Contains("chữ cái",error.Text);Assert.Equal(Visibility.Visible,error.Visibility);
    input.Text="Công ty 3M";Bind();
    Assert.False(Validation.GetHasError(input));Assert.Empty(error.Text);Assert.Equal(Visibility.Collapsed,error.Visibility);
   }
   catch(Exception ex){failure=ex;}
   finally{window?.Close();}
  }){IsBackground=true};
  thread.SetApartmentState(ApartmentState.STA);thread.Start();Assert.True(thread.Join(TimeSpan.FromSeconds(20)));
  if(failure is not null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
 }
 [Theory][InlineData("INDIVIDUAL","Collapsed")][InlineData("BUSINESS","Visible")][InlineData(null,"Collapsed")]
 public async Task Customer_type_is_read_only_and_controls_business_fields(string? type,string visibility)
 {
  var snapshot=new ContractSnapshotData(1,1,1,1,new(1,"Customer","Address",type=="BUSINESS"?"0123456789":null,"test@example.invalid","+84901234567",type),new(null,"Issuer","Address",null,null,null),[],[],[],new(100,30,30,70),null,null);
  var api=new Client{Value=Detail() with {Snapshot=snapshot,Resolution=type is null?"NEEDS_REVIEW":"RESOLVED"}};var vm=new ContractEditorViewModel(api);await vm.LoadAsync(1);
  Assert.Equal(visibility,vm.CustomerBusinessVisibility);Assert.Equal(0,api.Writes);
  if(type=="INDIVIDUAL")Assert.Contains("Customer",vm.CustomerSigner);
  if(type is null){Assert.False(vm.CanExport);Assert.Contains("thiếu loại",vm.CustomerKindLabel);}
 }
 private sealed class FixedClock(DateTimeOffset now):TimeProvider{public override DateTimeOffset GetUtcNow()=>now;}
 [Fact]public async Task Future_signing_is_blocked_using_controlled_clock_before_network()
 {
  var now=DateTimeOffset.Parse("2030-01-01T00:00:00Z");var api=new Client{Value=WithEvidence()};
  var vm=new ContractEditorViewModel(api,new FixedClock(now));await vm.LoadAsync(1);
  await vm.SignAsync(now.AddMinutes(1),true);Assert.Equal(0,api.Writes);Assert.Contains("CompletedSigningAt",vm.SigningFeedback);
 }
 [Theory][InlineData("CON.signed.pdf","application/pdf")][InlineData("../signed.pdf","application/pdf")]
 [InlineData("file.txt","text/plain")][InlineData("file.png","application/pdf")]
 public async Task Bad_upload_metadata_is_rejected_before_network(string name,string mime)
 {
  var api=new Client{Value=WithEvidence()};var vm=new ContractEditorViewModel(api);await vm.LoadAsync(1);await vm.LoadLimitsAsync();
  vm.Notes="Giữ dữ liệu";await vm.UploadAsync(name,mime,[1,2]);Assert.Equal(0,api.Writes);Assert.Equal("Giữ dữ liệu",vm.Notes);Assert.Contains("Files",vm.Message);
 }
 [Theory][InlineData("CustomerAddress",1000)][InlineData("CustomerRepresentative",250)]
 [InlineData("IssuerName",250)][InlineData("IssuerTaxCode",30)][InlineData("LegalTerms",20000)][InlineData("Notes",4000)]
 public async Task Oversized_contract_fields_are_kept_and_rejected_before_network(string field,int max)
 {
  var api=new Client();var vm=new ContractEditorViewModel(api){NewQuotationId=1};
  var property=typeof(ContractEditorViewModel).GetProperty(field)!;var raw=new string('Á',max+1);
  property.SetValue(vm,raw);await vm.SaveAsync();
  Assert.Equal(0,api.Writes);Assert.Equal(raw,property.GetValue(vm));Assert.Contains("Terms."+field,vm.Message);
 }
 [Fact]public async Task Export_requires_complete_terms_without_network_and_incomplete_draft_still_saves()
 {
  var api=new Client();var vm=new ContractEditorViewModel(api){NewQuotationId=1};
  await vm.SaveAsync();Assert.Equal(1,api.Writes);
  await vm.ActionAsync("export");Assert.Equal(1,api.Writes);Assert.Contains("Terms.",vm.Message);
 }
 [Fact]public async Task Revision_response_switches_to_editable_current_draft_and_clears_old_files()
 {
  var draft=Detail("DRAFT");
  var api=new Client{Value=WithEvidence(),Write=()=>Task.FromResult(draft)};
  var vm=new ContractEditorViewModel(api);await vm.LoadAsync(1);
  await vm.ActionAsync("revisions");
  Assert.True(vm.CanEdit);Assert.True(vm.CanExport);Assert.False(vm.CanPending);
  Assert.Equal(draft.Contract.Id,vm.Detail!.Contract.Id);Assert.Empty(vm.Files);
  Assert.Contains("Có thể sửa",vm.EditAvailability);
  vm.Notes="TEST sửa bản thay thế";await vm.SaveAsync();Assert.Equal(2,api.Writes);
 }
 [Fact]public async Task Exported_pdf_and_uploaded_evidence_are_separate_without_renumbering_or_deleting_records()
 {
  var rows=new ContractFileInfo[]{
   new(1,"CON-000001.pdf","application/pdf",70275,1,"same-hash","EXPORTED_FOR_SIGNATURE"),
   new(2,"test.pdf","application/pdf",45298,1,"test-hash","SIGNED_EVIDENCE"),
   new(3,"CON-000001.pdf","application/pdf",70275,2,"same-hash","SIGNED_EVIDENCE")};
  var api=new Client{Value=Detail("PENDING_CONFIRMATION") with {Files=rows}};var vm=new ContractEditorViewModel(api);await vm.LoadAsync(1);
  Assert.Single(vm.ExportedFiles);Assert.Equal(new long[]{2,3},vm.EvidenceFiles.Select(f=>f.Id));
  Assert.Equal(new int?[]{1,2},vm.EvidenceFiles.Select(f=>f.Position));Assert.Equal(3,vm.Files.Count);
  Assert.Contains("trùng nguyên nội dung",vm.EvidenceWarning);Assert.Equal(0,api.Writes);
 }
 [Fact]public async Task Same_filename_alone_does_not_claim_the_signed_file_is_identical_to_export()
 {
  var api=new Client{Value=Detail("PENDING_CONFIRMATION") with {Files=[
   new(1,"CON-000001.pdf","application/pdf",100,1,"export-hash","EXPORTED_FOR_SIGNATURE"),
   new(2,"CON-000001.pdf","application/pdf",110,1,"signed-hash","SIGNED_EVIDENCE")]}};
  var vm=new ContractEditorViewModel(api);await vm.LoadAsync(1);Assert.Empty(vm.EvidenceWarning);Assert.Equal(2,vm.Files.Count);
 }
 private static ContractDetail WithEvidence(string status="PENDING_CONFIRMATION")=>Detail(status) with {Files=[new(1,"signed-test.pdf","application/pdf",100,1,"test-hash","SIGNED_EVIDENCE")]};
 [Fact]public async Task Signing_without_signed_evidence_reports_visible_reason_without_calling_api()
 {
  var api=new Client{Value=Detail("PENDING_CONFIRMATION")};var vm=new ContractEditorViewModel(api);await vm.LoadAsync(1);
  await vm.SignAsync(DateTimeOffset.UtcNow,true);
  Assert.Equal(0,api.Writes);Assert.True(vm.SigningHasError);Assert.Contains("Thêm bằng chứng",vm.SigningFeedback);
  Assert.Equal("PENDING_CONFIRMATION",vm.Detail!.Contract.Status);
 }
 [Fact]public async Task Signing_displays_server_validation_near_the_action_and_preserves_input()
 {
  var api=new Client{Value=WithEvidence(),Write=()=>throw new AuthenticationApiException("Ngày ký sai",HttpStatusCode.BadRequest){ValidationErrors=new Dictionary<string,string[]>{["CompletedSigningAt"]=["Không ở tương lai."]}}};
  var vm=new ContractEditorViewModel(api);await vm.LoadAsync(1);vm.Notes="Giữ nội dung";
  await vm.SignAsync(DateTimeOffset.UtcNow,true);
  Assert.True(vm.SigningHasError);Assert.Contains("CompletedSigningAt",vm.SigningFeedback);Assert.Equal("Giữ nội dung",vm.Notes);Assert.False(vm.OutcomeUnknown);
 }
 [Fact]public async Task Signing_response_without_active_is_not_reported_as_success()
 {
  var api=new Client{Value=WithEvidence()};var vm=new ContractEditorViewModel(api);await vm.LoadAsync(1);
  await vm.SignAsync(DateTimeOffset.UtcNow,true);
  Assert.True(vm.SigningHasError);Assert.True(vm.OutcomeUnknown);Assert.DoesNotContain("Đã ghi nhận ký.",vm.SigningFeedback);
 }
 [Fact]public async Task Signing_shows_progress_ignores_repeat_and_only_confirms_returned_active()
 {
  var gate=new TaskCompletionSource<ContractDetail>();var api=new Client{Value=WithEvidence(),Write=()=>gate.Task};
  var vm=new ContractEditorViewModel(api);await vm.LoadAsync(1);
  var pending=vm.SignAsync(DateTimeOffset.UtcNow,true);Assert.Contains("Đang kiểm tra",vm.SigningFeedback);
  await vm.SignAsync(DateTimeOffset.UtcNow,true);Assert.Equal(1,api.Writes);
  gate.SetResult(WithEvidence("ACTIVE"));await pending;
  Assert.False(vm.SigningHasError);Assert.Contains("Đã ghi nhận ký",vm.SigningFeedback);Assert.Equal("ACTIVE",vm.Detail!.Contract.Status);
 }
 [Fact]public void Clearing_quote_picker_does_not_leave_a_hidden_old_quotation_id()
 {
  Exception? failure=null;
  var thread=new Thread(()=>
  {
   try
   {
    var model=new ContractEditorViewModel(new Client());
    var window=new Logistics.Admin.Wpf.Views.Contracts.ContractEditorWindow(model);
    var picker=(System.Windows.Controls.ComboBox)window.FindName("Quotes");
    var quote=new Logistics.Contracts.Quotations.QuotationSummaryResponse(7,"QUO-000007",2,"REQ-2","Khách kiểm thử",1,"Accepted",100,0,100,DateTimeOffset.MaxValue,null,1);
    picker.ItemsSource=new[]{quote};picker.SelectedItem=quote;
    Assert.Equal(7L,model.NewQuotationId);
    Assert.NotNull(picker.ItemTemplate);
    picker.ItemsSource=null;
    Assert.Null(model.NewQuotationId);
   }
   catch(Exception error){failure=error;}
  });
  thread.IsBackground=true;thread.SetApartmentState(ApartmentState.STA);thread.Start();
  Assert.True(thread.Join(TimeSpan.FromSeconds(20)));
  if(failure is not null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
 }
 [Theory]
 [InlineData("ExportedFilesGrid", 0)]
 [InlineData("FilesGrid", 0)]
 [InlineData("FilesGrid", 10)]
 public void Document_wheel_scrolls_the_form_at_grid_edges(string gridName, int fileCount)
 {
  Exception? failure = null;
  var thread = new Thread(() =>
  {
   try
   {
    var files = Enumerable.Range(1, fileCount)
     .Select(id => new ContractFileInfo(id, $"signed-{id}.pdf", "application/pdf", 100, id, $"hash-{id}", "SIGNED_EVIDENCE"))
     .ToArray();
    var model = new ContractEditorViewModel(new Client { Value = Detail("PENDING_CONFIRMATION") with { Files = files } });
    model.LoadAsync(1).GetAwaiter().GetResult();
    var window = new ContractEditorWindow(model);
    var content = Assert.IsType<Grid>(window.Content);

    void Layout()
    {
     content.UpdateLayout();
     content.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
     content.UpdateLayout();
    }

    content.Measure(new Size(1000, 570));
    content.Arrange(new Rect(0, 0, 1000, 570));
    Layout();
    var form = Assert.IsType<ScrollViewer>(window.FindName("FormScrollViewer"));
    var grid = Assert.IsType<DataGrid>(window.FindName(gridName));
    var inner = Assert.IsType<ScrollViewer>(grid.Template.FindName("DG_ScrollViewer", grid));

    void Wheel(int delta)
    {
     var args = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
     {
      RoutedEvent = Mouse.PreviewMouseWheelEvent
     };
     inner.RaiseEvent(args);
     if (!args.Handled)
     {
      args.RoutedEvent = Mouse.MouseWheelEvent;
      inner.RaiseEvent(args);
     }
     Layout();
    }

    form.ScrollToVerticalOffset(form.ScrollableHeight / 2);
    Layout();
    var formOffset = form.VerticalOffset;
    Assert.True(formOffset > 0);

    // A wheel-up at the first row or on an empty grid goes to the form.
    Wheel(120);
    Assert.True(form.VerticalOffset < formOffset);
    formOffset = form.VerticalOffset;

    if (fileCount > 0)
    {
     Wheel(-120);
     Assert.True(inner.VerticalOffset > 0);
     Assert.Equal(formOffset, form.VerticalOffset);
     inner.ScrollToBottom();
     Layout();
    }

    // A wheel-down from an empty grid or the last row also goes to the form.
    Wheel(-120);
    Assert.True(form.VerticalOffset > formOffset);
   }
   catch (Exception error)
   {
    failure = error;
   }
  }) { IsBackground = true };
  thread.SetApartmentState(ApartmentState.STA);
  thread.Start();
  Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "Contract editor scroll test timed out.");
  if (failure is not null)
   System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
 }
 private static ContractDetail Detail(string state="DRAFT")=>new(new(1,"CON-000001",1,"REQ-1",1,"QUO-000001","Khách hàng",1,state,100005,30002,70003,7,true,null,null,null),null,new(),[],"RESOLVED",null);
 private sealed class Client : IContractApiClient
 {
  public int Writes;public object? Input;public ContractDetail Value=Detail();public Func<Task<ContractDetail>>? Write;
  public Task<ContractPage> ListAsync(string? s,int p,string? status=null)=>Task.FromResult(new ContractPage([],0,p,25));
  public Task<ContractDetail> ReadAsync(long id)=>Task.FromResult(Value);
  public Task<ContractEvidenceLimits> LimitsAsync()=>Task.FromResult(new ContractEvidenceLimits(10,5_000_000,10_000_000));
  public Task<ContractDetail> WriteAsync(long? id,string action,object input,string key){Writes++;Input=input;return Write?.Invoke()??Task.FromResult(Value);}
  public Task<ContractDetail> UploadAsync(long id,long rv,string name,string mime,byte[] b,string key)=>WriteAsync(id,"upload",b,key);
  public Task<byte[]> DownloadAsync(long id,long file)=>Task.FromResult(Array.Empty<byte>());
  public Task<string> DepositAsync(long id)=>throw new AuthenticationApiException("Chưa tích hợp Khiêm",HttpStatusCode.ServiceUnavailable);
  public Task<string> CheckDepositAsync(long id)=>DepositAsync(id);
 }
 [Theory][InlineData("")][InlineData("legacy-v1")]
 public async Task Saving_contract_without_version_input_preserves_existing_terms_metadata(string version)
 {
  var api=new Client{Value=Detail() with {Terms=new(){LegalTerms="Điều khoản hợp đồng đã được lưu.",LegalTermsVersion=version}}};
  var vm=new ContractEditorViewModel(api);await vm.LoadAsync(1);
  vm.Notes="Bổ sung ghi chú";await vm.SaveAsync();
  var input=Assert.IsType<UpdateContractInput>(api.Input);
  Assert.Equal(version,input.Terms.LegalTermsVersion);
  Assert.Equal("Điều khoản hợp đồng đã được lưu.",input.Terms.LegalTerms);
  Assert.Equal(1,api.Writes);
 }
 [Fact]public async Task Phone_edges_are_trimmed_in_contract_input_only()
 {
  var api=new Client();var vm=new ContractEditorViewModel(api){NewQuotationId=1,IssuerPhone=" 0901234567 "};await vm.SaveAsync();
  Assert.Equal("0901234567",Assert.IsType<CreateContractInput>(api.Input).Terms.IssuerPhone);Assert.Equal(1,api.Writes);
 }
 [Fact]public async Task Evidence_limits_are_read_from_server_before_enabling_upload()
 {
  var api=new Client{Value=Detail("PENDING_CONFIRMATION")};var vm=new ContractEditorViewModel(api);await vm.LoadAsync(1);Assert.False(vm.CanUpload);
  await vm.LoadLimitsAsync();Assert.True(vm.CanUpload);Assert.Equal(10,vm.Limits!.MaxFiles);
 }
 [Fact]public async Task Upload_without_server_limits_preserves_form_and_never_calls_api()
 {
  var api=new Client{Value=Detail("PENDING_CONFIRMATION")};var vm=new ContractEditorViewModel(api);await vm.LoadAsync(1);
  vm.Notes="Giữ nguyên";await vm.UploadAsync("signed.pdf","application/pdf",[1]);
  Assert.Equal(0,api.Writes);Assert.Equal("Giữ nguyên",vm.Notes);Assert.Contains("giới hạn",vm.Message);
 }
 [Theory][InlineData(0)][InlineData(5_000_001)]
 public async Task Upload_rejects_empty_or_oversized_bytes_before_network(int size)
 {
  var api=new Client{Value=Detail("PENDING_CONFIRMATION")};var vm=new ContractEditorViewModel(api);await vm.LoadAsync(1);await vm.LoadLimitsAsync();
  await vm.UploadAsync("signed.pdf","application/pdf",new byte[size]);Assert.Equal(0,api.Writes);Assert.Contains("Files",vm.Message);
 }
 [Fact]public async Task Too_long_rejection_reason_is_preserved_without_sending()
 {
  var api=new Client{Value=Detail("PENDING_CONFIRMATION")};var vm=new ContractEditorViewModel(api);await vm.LoadAsync(1);
  vm.RejectionReason=new string('a',4001);await vm.RejectAsync();Assert.Equal(0,api.Writes);Assert.Equal(4001,vm.RejectionReason.Length);Assert.Contains("4000",vm.Message);
 }
 [Theory][InlineData("090123456")][InlineData("09012345678")][InlineData("090123456789")][InlineData("090 1234567")][InlineData("0９01234567")]
 public async Task Invalid_phone_does_not_send_or_modify_pasted_value(string input)
 {
  var api=new Client();var vm=new ContractEditorViewModel(api){NewQuotationId=1,IssuerPhone=input};await vm.SaveAsync();Assert.Equal(0,api.Writes);Assert.Equal(input,vm.IssuerPhone);
 }
 [Fact]public async Task Conflict_keeps_all_edited_fields()
 {
  var api=new Client{Write=()=>throw new AuthenticationApiException("RowVersion cũ",HttpStatusCode.Conflict)};var vm=new ContractEditorViewModel(api);await vm.LoadAsync(1);
  vm.LegalTerms="Giữ nguyên nội dung tôi nhập";await vm.SaveAsync();Assert.Equal("Giữ nguyên nội dung tôi nhập",vm.LegalTerms);Assert.False(vm.IsBusy);Assert.Contains("RowVersion",vm.Message);
 }
 [Fact]public async Task Timeout_blocks_repeat_and_preserves_input_until_read_check()
 {
  var api=new Client{Write=()=>throw new HttpRequestException()};var vm=new ContractEditorViewModel(api){NewQuotationId=1,Notes="Giữ lại"};await vm.SaveAsync();await vm.SaveAsync();
  Assert.Equal(1,api.Writes);Assert.True(vm.OutcomeUnknown);Assert.Equal("Giữ lại",vm.Notes);
 }
 [Fact]public async Task Double_click_during_save_is_ignored()
 {
  var gate=new TaskCompletionSource<ContractDetail>();var api=new Client{Write=()=>gate.Task};var vm=new ContractEditorViewModel(api){NewQuotationId=1};var pending=vm.SaveAsync();await vm.SaveAsync();Assert.Equal(1,api.Writes);gate.SetResult(Detail());await pending;Assert.False(vm.IsBusy);
 }
 [Fact]public async Task Active_and_historical_data_cannot_be_edited_or_replaced()
 {
  var api=new Client{Value=Detail("ACTIVE")};var vm=new ContractEditorViewModel(api);await vm.LoadAsync(1);await vm.SaveAsync();await vm.ActionAsync("revisions");Assert.Equal(0,api.Writes);Assert.False(vm.CanEdit);Assert.False(vm.CanPending);
 }
 [Fact]public async Task Export_rejects_unsaved_changes_and_signing_requires_explicit_confirmation()
 {
  var api=new Client();var vm=new ContractEditorViewModel(api);await vm.LoadAsync(1);vm.Notes="Chưa lưu";await vm.ActionAsync("export");Assert.Equal(0,api.Writes);Assert.Contains("chưa lưu",vm.Message);
  api.Value=Detail("PENDING_CONFIRMATION");await vm.LoadAsync(1);await vm.SignAsync(DateTimeOffset.UtcNow,false);Assert.Equal(0,api.Writes);
 }
 [Fact]public async Task Resend_email_needs_warning_confirmation_and_does_not_request_a_new_link()
 {
  var api=new Client{Value=Detail("ACTIVE") with {Delivery=new("UNKNOWN",1,"SMTP_OUTCOME_UNKNOWN",null,true)}};var vm=new ContractEditorViewModel(api);await vm.LoadAsync(1);
  await vm.ActionAsync("resend");Assert.Equal(0,api.Writes);await vm.ActionAsync("resend",true);
  Assert.True(Assert.IsType<ContractResendInput>(api.Input).ConfirmPossibleDuplicate);Assert.Equal(1,api.Writes);
 }
}
