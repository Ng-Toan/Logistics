using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Contracts;
using Logistics.Contracts.Quotations;
using Logistics.Contracts.Staff;

namespace Logistics.Admin.Wpf.ViewModels;

public sealed class ContractListViewModel(IContractApiClient api, IAuthenticationSession? session = null) : BaseViewModel
{
    public static IReadOnlyList<RequestStatusOption> StatusOptions { get; } =
    [
        new("", "Tất cả trạng thái"), new("DRAFT", "Bản nháp"),
        new("PENDING_CONFIRMATION", "Chờ xác nhận"), new("ACTIVE", "Đang hiệu lực"),
        new("REJECTED", "Đã từ chối"), new("REVISION_REQUESTED", "Yêu cầu chỉnh sửa"),
        new("SUPERSEDED", "Đã thay thế"), new("EXPIRED_UNPAID_DEPOSIT", "Hết hạn cọc")
    ];

    public bool IsStaff => WorkspaceAccess.IsStaff(session);
    public IReadOnlyList<RequestStatusOption> ReviewStatusOptions => IsStaff
        ? StatusOptions.Concat(StaffReviewFilters.Options).ToArray() : StatusOptions;
    public ObservableCollection<ContractSummary> Items { get; } = [];
    private string _search="",_status="";
    public string Search { get=>_search;set{if(SetProperty(ref _search,value??""))OnPropertyChanged(nameof(CanSearch));} }
    public string Status { get=>_status;set=>SetProperty(ref _status,value??""); }
    public int Page { get; private set; } = 1;
    public int Total { get; private set; }
    public string PageLabel => $"Trang {Page} · Tổng {Total} hợp đồng";
    public bool CanPrevious => IsIdle && Page > 1;
    public bool CanNext => IsIdle && (long)Page * 25 < Total;
    public bool CanOpenDetail => IsIdle && Selected is not null;
    public bool CanSearch => IsIdle && !string.IsNullOrWhiteSpace(Search);

    private ContractSummary? _selected;
    public ContractSummary? Selected
    {
        get => _selected;
        set
        {
            if (SetProperty(ref _selected, value)) OnPropertyChanged(nameof(CanOpenDetail));
        }
    }

    private bool _busy;
    public bool IsBusy
    {
        get => _busy;
        private set
        {
            if (!SetProperty(ref _busy, value)) return;
            OnPropertyChanged(nameof(IsIdle));
            OnPropertyChanged(nameof(CanPrevious));
            OnPropertyChanged(nameof(CanNext));
            OnPropertyChanged(nameof(CanOpenDetail));
            OnPropertyChanged(nameof(CanSearch));
        }
    }

    public bool IsIdle => !IsBusy;
    private string _message = "";
    public string Message { get => _message; private set => SetProperty(ref _message, value); }
    private string? _appliedSearch;
    private string? _appliedStatus;
    private long _readRevision;

    public async Task LoadAsync(int page = 1)
    {
        var revision=++_readRevision;
        var search = Search.Trim();
        var status = Status.Trim();
        if (search != _appliedSearch || status != _appliedStatus) page = 1;
        IsBusy = true;
        Message = "Đang tải hợp đồng…";
        try
        {
            var result = await api.ListAsync(search, page, status);
            if(revision!=_readRevision)return;
            Items.Clear();
            Selected = null;
            foreach (var row in result.Items) Items.Add(row);
            Page = result.Page;
            Total = result.TotalCount;
            _appliedSearch = search;
            _appliedStatus = status;
            Message = Total == 0 ? "Chưa có hợp đồng phù hợp." : $"Đã tải {Items.Count} hợp đồng.";
        }
        catch (Exception e)
        {
            if(revision!=_readRevision)return;
            Items.Clear();
            Selected = null;
            Page = 1;
            Total = 0;
            Message = "Tải thất bại: " + e.Message;
        }
        finally
        {
            if(revision==_readRevision)
            {
                OnPropertyChanged(nameof(PageLabel));
                IsBusy = false;
            }
        }
    }
}

public sealed class ContractEditorViewModel(IContractApiClient api,TimeProvider? clock=null,IAuthenticationSession? session=null) : BaseViewModel, System.ComponentModel.IDataErrorInfo
{
 private bool _validateCompleteTerms;
 public string Error=>"";
 public string this[string field]=>ContractTermsValidation.Validate(Input(),_validateCompleteTerms,Detail?.Snapshot?.Customer.CustomerType)
  .TryGetValue("Terms."+field,out var errors)?string.Join("\n",errors):"";
 private readonly TimeProvider _clock=clock??TimeProvider.System;
 public ContractDetail? Detail{get;private set;}public long? NewQuotationId{get;set;}
 public ContractTermsInput Terms{get;private set;}=new();
 public string CustomerAddress{get;set;}="";public string CustomerRepresentative{get;set;}="";public string CustomerTitle{get;set;}="";
 public string IssuerName{get;set;}="";public string IssuerAddress{get;set;}="";public string IssuerTaxCode{get;set;}="";
 public string IssuerRepresentative{get;set;}="";public string IssuerTitle{get;set;}="";public string IssuerPhone{get;set;}="";
 public string LegalTerms{get;set;}="";public string LegalTermsVersion{get;set;}="";public string Notes{get;set;}="";
 public string RejectionReason{get;set;}="";
 public string CustomerKindLabel=>Detail?.Snapshot?.Customer.CustomerType switch {"INDIVIDUAL"=>"Khách cá nhân", "BUSINESS"=>"Khách doanh nghiệp", _=>Detail is null?"Loại khách được lấy từ hồ sơ khi lưu nháp":"Snapshot lịch sử thiếu loại khách — cần đối soát"};
 public string CustomerBusinessVisibility=>Detail?.Snapshot?.Customer.CustomerType=="BUSINESS"?"Visible":"Collapsed";
 public string CustomerIdentity=>Detail?.Snapshot is {} s?$"{s.Customer.Name} · SĐT: {s.Customer.Phone} · Email: {s.Customer.Email}" : "Thông tin khách sẽ được chụp từ hồ sơ khi lưu nháp.";
 public string CustomerSigner=>Detail?.Snapshot?.Customer.CustomerType=="INDIVIDUAL"?$"Người ký (tự ký): {Detail.Snapshot.Customer.Name}":Detail?.Snapshot?.Customer.CustomerType=="BUSINESS"?$"Mã số thuế: {Detail.Snapshot.Customer.TaxCode}":"Không tự suy ra loại khách từ hồ sơ hiện tại.";
 private string _signingFeedback="";public string SigningFeedback{get=>_signingFeedback;private set=>SetProperty(ref _signingFeedback,value);}
 private bool _signingHasError;public bool SigningHasError{get=>_signingHasError;private set=>SetProperty(ref _signingHasError,value);}
 public ObservableCollection<ContractFileInfo> Files{get;}=[];
 public IEnumerable<ContractFileInfo> ExportedFiles=>Files.Where(f=>f.Purpose=="EXPORTED_FOR_SIGNATURE");
 public IEnumerable<ContractFileInfo> EvidenceFiles=>Files.Where(f=>f.Purpose=="SIGNED_EVIDENCE").OrderBy(f=>f.Position);
 private ContractFileInfo? _selectedDocument;
 public ContractFileInfo? SelectedDocument
 {
  get=>_selectedDocument;
  set{if(SetProperty(ref _selectedDocument,value))NotifyDocumentActions();}
 }
 private int SelectedEvidenceIndex=>SelectedDocument is {Purpose:"SIGNED_EVIDENCE"} file
  ?EvidenceFiles.ToList().FindIndex(f=>f.Id==file.Id):-1;
 private bool ContainsDocument(ContractFileInfo file)=>Files.Any(f=>f.Id==file.Id&&f.Purpose==file.Purpose);
 public bool CanDownloadDocument=>!IsStaff&&!IsBusy&&Detail is not null&&SelectedDocument is {} file&&ContainsDocument(file);
 public bool CanDeleteEvidence=>CanPending&&SelectedEvidenceIndex>=0;
 public bool CanMoveEvidenceUp=>CanDeleteEvidence&&SelectedEvidenceIndex>0;
 public bool CanMoveEvidenceDown=>CanDeleteEvidence&&SelectedEvidenceIndex<EvidenceFiles.Count()-1;
 private void NotifyDocumentActions()
 {
  foreach(var name in new[]{nameof(CanDownloadDocument),nameof(CanDeleteEvidence),nameof(CanMoveEvidenceUp),nameof(CanMoveEvidenceDown)})OnPropertyChanged(name);
 }
 public string EvidenceWarning=>EvidenceFiles.Any(e=>!string.IsNullOrWhiteSpace(e.Sha256)&&ExportedFiles.Any(p=>string.Equals(p.Sha256,e.Sha256,StringComparison.OrdinalIgnoreCase)))
  ?"Có bằng chứng trùng nguyên nội dung với PDF xuất để ký. Kiểm tra lại bản đã ký; việc upload lại PDF ban đầu không chứng minh đã ký. Không có tài liệu nào bị tự xóa."
  :"";
 private sealed record PendingContractWrite(
  long? ContractId,
  long? NewQuotationId,
  string Operation,
  string IdempotencyKey,
  long PriorRowVersion,
  Func<ContractDetail,bool> ResolutionPredicate,
  Func<string,Task<ContractDetail>> ReplayAction,
  string SuccessMessage);
 private long _readGeneration;
 private PendingContractWrite? _pendingWrite;
 private bool _busy;public bool IsBusy{get=>_busy;private set{SetProperty(ref _busy,value);Notify();}}public bool IsIdle=>!IsBusy;
 private bool _unknown;public bool OutcomeUnknown{get=>_unknown;private set{SetProperty(ref _unknown,value);Notify();}}
 public bool CanRetryPendingWrite=>!IsBusy&&_pendingWrite is not null;
 private string _message="Nhập thông tin từ nguồn đã kiểm tra. Không tự điền dữ liệu pháp lý.";public string Message{get=>_message;private set=>SetProperty(ref _message,value);}
 public bool CanEdit=>!IsBusy&&!OutcomeUnknown&&(Detail is null||WorkspaceAccess.CanEdit(session,Detail.Contract.InternalReview))&&(Detail is null||Detail.Contract is {Status:"DRAFT",IsCurrent:true}&&Detail.Resolution!="NEEDS_REVIEW");
 public string EditAvailability=>IsBusy?"Đang xử lý…":OutcomeUnknown?"Đang khóa sửa vì kết quả thao tác trước chưa rõ. Tải lại trạng thái để kiểm tra."
  :Detail is null?"Chưa lưu hợp đồng.":$"{Detail.Contract.Number} · {Detail.Contract.Status} · {(Detail.Contract.IsCurrent?"Bản hiện hành":"Không phải bản hiện hành")} · "
   +(Detail.Resolution=="NEEDS_REVIEW"?"Dữ liệu cần đối soát; chưa cho chỉnh sửa.":Detail.Contract.InternalReview?.Status=="APPROVED"?"Sửa nội dung đã duyệt sẽ hủy phê duyệt cũ; cần gửi duyệt lại trước khi xuất PDF.":CanEdit?"Có thể sửa và lưu nháp.":"Chỉ đọc; chỉ bản nháp hiện hành được phép sửa mới có thể lưu.");
 public bool IsStaff=>WorkspaceAccess.IsStaff(session);
 public bool CanOpenTrips=>!IsStaff;
 public string ReceivedSummary=>Detail is null?"":$"Đã thu theo giao dịch thành công hợp lệ: {Detail.Contract.ValidPaidAmount:N0} VND · Còn phải thu theo thực thu: {Math.Max(0,Detail.Contract.Total-Detail.Contract.ValidPaidAmount):N0} VND."
  +(Detail.Contract.ValidPaidAmount>Detail.Contract.Total?" Thực thu vượt tổng hợp đồng; cần đối chiếu.":"");
 public System.Windows.Visibility AdminVisibility=>IsStaff?System.Windows.Visibility.Collapsed:System.Windows.Visibility.Visible;
 public System.Windows.Visibility ReviewVisibility=>session?.StaffWorkflowEnabled==true&&Detail is not null?System.Windows.Visibility.Visible:System.Windows.Visibility.Collapsed;
 public bool CanSubmitReview=>session?.StaffWorkflowEnabled==true&&CanEdit&&Detail?.Contract.InternalReview?.Status is "NOT_SUBMITTED" or "RETURNED";
 public bool CanDecideReview=>session?.StaffWorkflowEnabled==true&&!IsStaff&&!IsBusy&&!OutcomeUnknown&&Detail?.Contract is {Status:"DRAFT",IsCurrent:true,InternalReview.Status:"PENDING_REVIEW"};
 public string ReviewStatus=>WorkspaceAccess.ReviewLabel(Detail?.Contract.InternalReview);
 public string? ReturnedReason=>Detail?.Contract.InternalReview?.ReturnReason;
 private string _reviewReason="";
 private bool _returnReviewOpen,_validateReviewReason;
 public string ReviewReason
 {
  get=>_reviewReason;
  set{if(SetProperty(ref _reviewReason,value??"")){_validateReviewReason=true;NotifyReturnReview();}}
 }
 public bool IsReturnReviewOpen=>_returnReviewOpen;
 public bool CanConfirmReturnReview=>IsReturnReviewOpen&&CanDecideReview&&ContractReviewValidation.ReasonError(ReviewReason) is null;
 public string ReviewReasonError=>_validateReviewReason?ContractReviewValidation.ReasonError(ReviewReason)??"":"";
 public System.Windows.Visibility ReviewDecisionVisibility=>!IsStaff&&!IsReturnReviewOpen&&Detail?.Contract is {Status:"DRAFT",IsCurrent:true,InternalReview.Status:"PENDING_REVIEW"}
  ?System.Windows.Visibility.Visible:System.Windows.Visibility.Collapsed;
 public System.Windows.Visibility SubmitReviewVisibility=>Detail?.Contract is {Status:"DRAFT",IsCurrent:true,InternalReview.Status:"NOT_SUBMITTED" or "RETURNED"}
  ?System.Windows.Visibility.Visible:System.Windows.Visibility.Collapsed;
 public bool BeginReturnReview()
 {
  if(!CanDecideReview||IsReturnReviewOpen)return false;
  _returnReviewOpen=true;NotifyReturnReview();return true;
 }
 public void CancelReturnReview(){if(!IsBusy)ResetReturnReview();}
 private void ResetReturnReview()
 {
  _returnReviewOpen=false;_validateReviewReason=false;_reviewReason="";
  OnPropertyChanged(nameof(ReviewReason));NotifyReturnReview();
 }
 private void NotifyReturnReview()
 {
  foreach(var name in new[]{nameof(IsReturnReviewOpen),nameof(CanConfirmReturnReview),nameof(ReviewReasonError),nameof(ReviewDecisionVisibility),nameof(SubmitReviewVisibility)})OnPropertyChanged(name);
 }
 public bool CanExport=>!IsBusy&&!OutcomeUnknown&&Detail?.Contract is {Status:"DRAFT",IsCurrent:true}
  &&Detail.Resolution!="NEEDS_REVIEW"&&WorkspaceAccess.CanPublish(session,Detail.Contract.InternalReview);
 public string ExportAvailability=>IsBusy?"Đang xử lý…":OutcomeUnknown?"Kết quả thao tác trước chưa rõ. Tải lại trạng thái trước khi xuất PDF."
  :Detail is null?"Lưu nháp trước khi xuất PDF để ký."
  :IsStaff?"Admin thực hiện xuất PDF chính thức để ký."
  :!Detail.Contract.IsCurrent?"Chỉ xuất PDF cho hợp đồng hiện hành."
  :Detail.Resolution=="NEEDS_REVIEW"?"Dữ liệu hợp đồng cần đối soát trước khi xuất PDF."
  :Detail.Contract.Status=="PENDING_CONFIRMATION"?"PDF chính thức đã được tạo. Chọn file trong bảng bên dưới để tải."
  :Detail.Contract.Status!="DRAFT"?"Chỉ xuất PDF từ hợp đồng nháp hiện hành."
  :session?.StaffWorkflowEnabled==true&&Detail.Contract.InternalReview?.Status!="APPROVED"?"Hợp đồng cần được duyệt nội bộ trước khi xuất PDF."
  :"Có thể xuất PDF chính thức để ký; không cần bấm Lưu nháp lại sau khi duyệt.";
 public bool CanPending=>!IsStaff&&!IsBusy&&!OutcomeUnknown&&Detail?.Contract is {Status:"PENDING_CONFIRMATION",IsCurrent:true};
 public ContractEvidenceLimits? Limits{get;private set;}
 public bool CanUpload=>CanPending&&Limits is {} limits&&EvidenceFiles.Count()<limits.MaxFiles&&EvidenceFiles.Sum(f=>f.ByteLength)<limits.MaxTotalBytes;
 public string EvidenceHint=>Limits is {} l?$"PDF/JPG/PNG · tối đa {l.MaxFiles} file · {l.MaxFileBytes:N0} byte/file · tổng {l.MaxTotalBytes:N0} byte. Upload không tự ACTIVE; bản ký giữ nguyên bytes.":"Chưa tải được giới hạn bằng chứng từ server. Chưa cho upload để tránh dùng sai cấu hình.";
 public async Task LoadLimitsAsync()
 {
  if(IsStaff)return;
  try{Limits=await api.LimitsAsync();OnPropertyChanged(nameof(Limits));OnPropertyChanged(nameof(EvidenceHint));OnPropertyChanged(nameof(CanUpload));}
  catch(Exception e){Message="Không tải được giới hạn bằng chứng: "+e.Message;}
 }
 public async Task LoadDefaultsAsync(ISystemSettingsApiClient? settings = null)
 {
  if(Detail is not null)return;
  settings ??= SystemSettingsApiClient.Current;if(settings is null)return;
  try {
   var v=await settings.DefaultsAsync();if(Detail is not null)return;
   if(string.IsNullOrWhiteSpace(IssuerName))IssuerName=v.CompanyName;
   if(string.IsNullOrWhiteSpace(IssuerAddress))IssuerAddress=v.CompanyAddress;
   if(string.IsNullOrWhiteSpace(IssuerTaxCode))IssuerTaxCode=v.CompanyTaxCode;
   if(string.IsNullOrWhiteSpace(IssuerPhone))IssuerPhone=v.CompanyPhone;
   if(string.IsNullOrWhiteSpace(IssuerRepresentative))IssuerRepresentative=v.IssuerRepresentative;
   if(string.IsNullOrWhiteSpace(IssuerTitle))IssuerTitle=v.IssuerTitle;
   if(string.IsNullOrWhiteSpace(LegalTerms))LegalTerms=v.DefaultLegalTerms;
   OnPropertyChanged("");
  } catch(SystemSettingsApiException e) {Message="Chưa điền được cấu hình công ty: "+e.Message;}
 }
 public bool CanResend=>!IsStaff&&!IsBusy&&!OutcomeUnknown&&Detail?.Contract.Status=="ACTIVE"&&Detail.Delivery?.State is "FAILED" or "UNKNOWN" or "SENT";
 public string Title=>Detail is null?"Tạo hợp đồng từ báo giá đã chấp nhận":$"{Detail.Contract.Number} · Phiên bản {Detail.Contract.Version} · {Detail.Contract.Status}";
 public string AmountSummary=>Detail is null?"Số tiền được lấy từ báo giá đã được khách hàng chấp nhận.":$"Tổng {Detail.Contract.Total:N0} VND · Cọc theo hợp đồng {Detail.Contract.Deposit:N0} VND · Phần thanh toán sau theo hợp đồng {Detail.Contract.Remaining:N0} VND";
 public string DeliverySummary=>Detail?.Delivery is not {} d?"Chưa có email hợp đồng; chỉ tạo công việc sau khi ACTIVE.":$"Email: {DeliveryState(d.State)} · {d.AttemptCount} lần · {DeliveryError(d.ErrorCode)} · Hạn cọc: {(Detail.Contract.DepositDueAt?.ToOffset(TimeSpan.FromHours(7)).ToString("dd/MM/yyyy HH:mm")??"chưa bắt đầu")}";
 private static string DeliveryState(string s)=>s switch{"PENDING"=>"Đang chờ","PROCESSING"=>"Đang xử lý","SENT"=>"Đã gửi","FAILED"=>"Gửi thất bại","UNKNOWN"=>"Chưa xác định kết quả",_=>s};
 private static string DeliveryError(string? s)=>s switch{
  null=>"", "RECIPIENT_CHANGED_OR_UNVERIFIED"=>"Email khách đã thay đổi/chưa xác minh; cần báo người phụ trách, không đổi người nhận tự động",
  "CONFIGURATION_OR_PAYMENT_ADAPTER"=>"Thiếu cấu hình hoặc link cọc chưa khả dụng", "PAYMENT_LINK_UNAVAILABLE"=>"Chưa lấy được link cọc",
  "SMTP_OUTCOME_UNKNOWN" or "EXTERNAL_OUTCOME_UNKNOWN" or "LEASE_EXPIRED"=>"Có thể đã gửi email; cần kiểm tra trước khi gửi lại",
  "SMTP_CONFIGURATION"=>"Cấu hình gửi email chưa hợp lệ", "FILE_OR_RECIPIENT_INVALID"=>"Tài liệu hoặc người nhận cần kiểm tra", _=>s};
 private string _deposit="Chưa đọc trạng thái cọc; không tự suy ra đã nhận cọc.";
 public string DepositSummary{get=>_deposit;private set=>SetProperty(ref _deposit,value);}
 private ContractTermsInput Input()=>new(){CustomerAddress=CustomerAddress,CustomerRepresentative=Detail?.Snapshot?.Customer.CustomerType=="INDIVIDUAL"?Detail.Snapshot.Customer.Name:CustomerRepresentative,CustomerTitle=Detail?.Snapshot?.Customer.CustomerType=="INDIVIDUAL"?"":CustomerTitle,IssuerName=IssuerName,IssuerAddress=IssuerAddress,IssuerTaxCode=IssuerTaxCode,IssuerRepresentative=IssuerRepresentative,IssuerTitle=IssuerTitle,IssuerPhone=IssuerPhone.Trim(),LegalTerms=LegalTerms,LegalTermsVersion=LegalTermsVersion,Notes=Notes};
 private void Apply(ContractDetail d)
 {
  _validateCompleteTerms=false;
  if(Detail?.Contract.Id!=d.Contract.Id||Detail?.Contract.RowVersion!=d.Contract.RowVersion||Detail?.Contract.InternalReview?.Status!=d.Contract.InternalReview?.Status)
   ResetReturnReview();
  Detail=d;Terms=d.Terms??new();CustomerAddress=Terms.CustomerAddress;CustomerRepresentative=Terms.CustomerRepresentative;CustomerTitle=Terms.CustomerTitle;
  IssuerName=Terms.IssuerName;IssuerAddress=Terms.IssuerAddress;IssuerTaxCode=Terms.IssuerTaxCode;IssuerRepresentative=Terms.IssuerRepresentative;IssuerTitle=Terms.IssuerTitle;IssuerPhone=Terms.IssuerPhone;
  LegalTerms=Terms.LegalTerms;LegalTermsVersion=Terms.LegalTermsVersion;Notes=Terms.Notes;
  SelectedDocument=null;Files.Clear();foreach(var f in d.Files)Files.Add(f);OnPropertyChanged("");Notify();
 }
 private void Notify(){foreach(var n in new[]{nameof(IsIdle),nameof(CanEdit),nameof(EditAvailability),nameof(CanExport),nameof(ExportAvailability),nameof(CanPending),nameof(CanUpload),nameof(CanResend),nameof(CanRetryPendingWrite),nameof(Title),nameof(AmountSummary),nameof(DeliverySummary),nameof(ReviewVisibility),nameof(CanSubmitReview),nameof(CanDecideReview),nameof(ReviewStatus),nameof(ReturnedReason)})OnPropertyChanged(n);NotifyReturnReview();NotifyDocumentActions();}
 public async Task LoadAsync(long id)
 {
  if(IsBusy)return;
  var generation=++_readGeneration;
  IsBusy=true;
  try
  {
   var loaded=await api.ReadAsync(id);
   if(generation!=_readGeneration)return;
   Apply(loaded);
   if(_pendingWrite is {} pending&&MatchesPendingTarget(pending,loaded))
   {
    if(pending.ResolutionPredicate(loaded))
    {
     _pendingWrite=null;
     OutcomeUnknown=false;
     Message="Đã đối chiếu và xác nhận kết quả thao tác trước đó từ máy chủ.";
     return;
    }

    OutcomeUnknown=true;
    Message=loaded.Contract.RowVersion==pending.PriorRowVersion
     ?"Dữ liệu tải lại chưa thay đổi. Thao tác trước vẫn tạm khóa và giữ nguyên mã thao tác cũ để tránh tạo lệnh trùng."
     :"Hợp đồng đã có cập nhật khác nhưng chưa khớp với thao tác đang chờ. Vẫn giữ khóa để đối soát.";
    return;
   }

   if(_pendingWrite is null)
   {
    OutcomeUnknown=false;
   }
   Message=Detail!.Resolution=="NEEDS_REVIEW"?"Dữ liệu lịch sử cần đối soát; không tự suy ra current hoặc snapshot.":"Đã tải dữ liệu từ máy chủ. Chỉ lưu khi bạn bấm thao tác.";
  }
  catch(Exception e)when(e is AuthenticationApiException or HttpRequestException or TaskCanceledException or IOException or JsonException)
  {
   if(generation!=_readGeneration)return;
   Message=_pendingWrite is not null
    ?"Chưa tải lại được hợp đồng. Vẫn giữ khóa thao tác trước cho đến khi đối chiếu xong."
    :UserFacingError.Format(e,"Không tải được hợp đồng. Vui lòng thử lại.");
  }
  catch(Exception e)
  {
   if(generation!=_readGeneration)return;
   Message=UserFacingError.Format(e,"Không tải được hợp đồng. Vui lòng thử lại.");
  }
  finally{IsBusy=false;}
 }
 private static bool MatchesPendingTarget(PendingContractWrite pending,ContractDetail loaded)
  =>pending.ContractId.HasValue?loaded.Contract.Id==pending.ContractId.Value:pending.NewQuotationId.HasValue&&loaded.Contract.QuotationId==pending.NewQuotationId.Value;
 public async Task RetryPendingWriteAsync()
 {
  if(IsBusy||_pendingWrite is not {} pending)return;
  await ExecuteAttemptAsync(pending);
 }
 private Task Execute(string operation,Func<ContractDetail,bool> resolutionPredicate,Func<string,Task<ContractDetail>> action,string success)
 {
  if(IsBusy||OutcomeUnknown)return Task.CompletedTask;
  var pending=new PendingContractWrite(
   Detail?.Contract.Id,
   Detail is null?NewQuotationId:null,
   operation,
   Guid.NewGuid().ToString("N"),
   Detail?.Contract.RowVersion??0,
   resolutionPredicate,
   action,
   success);
  return ExecuteAttemptAsync(pending);
 }
 private async Task ExecuteAttemptAsync(PendingContractWrite pending)
 {
  if(IsBusy)return;
  IsBusy=true;
  try
  {
   Apply(await pending.ReplayAction(pending.IdempotencyKey));
   _pendingWrite=null;
   OutcomeUnknown=false;
   Message=pending.SuccessMessage;
  }
  catch(AuthenticationApiException e)when(e.OutcomeUnknown||(int?)e.StatusCode>=500)
  {
   _pendingWrite=pending;
   OutcomeUnknown=true;
   Message="Máy chủ chưa xác nhận kết quả thao tác. Dữ liệu đang nhập và mã thao tác cũ được giữ nguyên; tải lại trạng thái để đối chiếu hoặc thử lại bằng đúng mã cũ.";
  }
  catch(Exception e)when(e is TaskCanceledException or HttpRequestException or IOException or JsonException)
  {
   _pendingWrite=pending;
   OutcomeUnknown=true;
   Message="Chưa xác định kết quả server. Dữ liệu đang nhập và mã thao tác cũ được giữ nguyên; tải lại để kiểm tra trước khi thao tác mới.";
  }
  catch(AuthenticationApiException e)when(e.StatusCode==System.Net.HttpStatusCode.Conflict)
  {
   _pendingWrite=null;
   OutcomeUnknown=false;
   Message="Hồ sơ vừa thay đổi hoặc trạng thái không còn hợp lệ. Bấm Tải lại trạng thái. "+UserFacingError.Format(e,"Dữ liệu không còn khớp.");
  }
  catch(AuthenticationApiException e)when(e.ValidationErrors is not null)
  {
   _pendingWrite=null;
   OutcomeUnknown=false;
   Message=string.Join("\n",e.ValidationErrors.SelectMany(p=>p.Value.Select(v=>p.Key+": "+v)));
  }
  catch(Exception e)
  {
   _pendingWrite=null;
   OutcomeUnknown=false;
   Message=UserFacingError.Format(e,"Không thực hiện được thao tác hợp đồng.");
  }
  finally{IsBusy=false;}
 }
 public async Task SaveAsync()
 {
  if(!CanEdit)return;
  _validateCompleteTerms=false;OnPropertyChanged("");
  var terms=Input();var errors=ContractTermsValidation.Validate(terms);
  if(errors.Count>0){Message=string.Join("\n",errors.SelectMany(p=>p.Value.Select(v=>p.Key+": "+v)));return;}
  terms=ContractTermsValidation.Normalize(terms);
  if(Detail is null&&NewQuotationId is not >0){Message="Chọn báo giá đã được khách chấp nhận trước.";return;}
  var priorRv=Detail?.Contract.RowVersion??0;
  var quotationId=NewQuotationId;
  var savedTerms=terms;
  if(Detail is null)
  {
   await Execute(
    "create",
    d=>d.Contract.QuotationId==quotationId&&d.Terms==savedTerms,
    key=>api.WriteAsync(null,"",new CreateContractInput(quotationId!.Value,savedTerms),key),
    "Đã lưu nháp; chưa xuất PDF hoặc gửi email.");
  }
  else
  {
   var contractId=Detail.Contract.Id;
   await Execute(
    "draft",
    d=>d.Contract.RowVersion>priorRv&&d.Terms==savedTerms,
    key=>api.WriteAsync(contractId,"draft",new UpdateContractInput(priorRv,savedTerms),key),
    "Đã lưu nháp; chưa xuất PDF hoặc gửi email.");
  }
 }
 public async Task ReviewAsync(string action)
 {
  if(action is not ("submit" or "approve" or "return"))return;
  if(Detail is not {} detail||(action=="submit"?!CanSubmitReview:!CanDecideReview))return;
  if(action=="return"&&!IsReturnReviewOpen){BeginReturnReview();return;}
  if(IsReturnReviewOpen&&action!="return")return;
  if(action=="submit"&&Input()!=Terms){Message="Lưu nội dung nháp trước khi gửi duyệt.";return;}
  if(action=="return"&&ContractReviewValidation.ReasonError(ReviewReason) is {} error)
  {_validateReviewReason=true;NotifyReturnReview();Message=error;return;}
  var submittedReason=action=="return"?ReviewReason.Trim():null;
  var previousVersion=detail.Contract.RowVersion;
  object input=action=="return"
   ?new ReturnInternalReviewRequest{RowVersion=previousVersion,Reason=submittedReason!}
   :new InternalReviewVersionRequest{RowVersion=previousVersion};
  Func<ContractDetail,bool> predicate=action switch
  {
   "submit"=>d=>d.Contract.InternalReview?.Status=="PENDING_REVIEW",
   "approve"=>d=>d.Contract.InternalReview?.Status=="APPROVED",
   _=>d=>d.Contract.InternalReview?.Status=="RETURNED"&&string.Equals(d.Contract.InternalReview?.ReturnReason?.Trim(),submittedReason,StringComparison.Ordinal)
  };
  await Execute(
   $"internal-review/{action}",
   predicate,
   key=>api.WriteAsync(detail.Contract.Id,$"internal-review/{action}",input,key),
   "Đã cập nhật duyệt nội bộ.");
  if(Detail?.Contract.RowVersion!=previousVersion)ResetReturnReview();
 }
 public Task ActionAsync(string action,bool confirmPossibleDuplicate=false)
 {
  if(IsStaff||Detail is null)return Task.CompletedTask;
  if(action=="export"&&JsonSerializer.Serialize(Input())!=JsonSerializer.Serialize(Terms)){Message="Có nội dung chưa lưu. Lưu nháp thành công trước khi xuất PDF.";return Task.CompletedTask;}
  if(action=="export")
  {
   var type=Detail.Snapshot?.Customer.CustomerType;
   _validateCompleteTerms=true;OnPropertyChanged("");
   if(type=="BUSINESS"&&!Logistics.Contracts.Customers.CustomerValidation.IsBusinessTaxCode(Detail.Snapshot?.Customer.TaxCode)){Message="Customer.TaxCode: Khách hàng doanh nghiệp cần mã số thuế gồm 10 hoặc 13 chữ số.";return Task.CompletedTask;}
   var errors=ContractTermsValidation.Validate(Input(),true,type);
   if(errors.Count>0){Message=string.Join("\n",errors.SelectMany(p=>p.Value.Select(v=>p.Key+": "+v)));return Task.CompletedTask;}
  }
  if(action=="export"&&!CanExport||action=="revisions"&&!CanPending||action=="resend"&&!CanResend)return Task.CompletedTask;
  if(action=="resend"&&!confirmPossibleDuplicate){Message="Cần xác nhận nguy cơ email trùng trước khi gửi lại.";return Task.CompletedTask;}
  var d=Detail;
  var priorContractId=d.Contract.Id;
  var priorAttempts=d.Delivery?.AttemptCount??0;
  object input=action=="resend"?new ContractResendInput(d.Contract.RowVersion,confirmPossibleDuplicate):new ContractVersionInput(d.Contract.RowVersion);
  Func<ContractDetail,bool> predicate=action switch
  {
   "export"=>read=>read.Contract.Status=="PENDING_CONFIRMATION"&&read.Files.Any(f=>f.Purpose=="EXPORTED_FOR_SIGNATURE"),
   "revisions"=>read=>(read.Contract.Id!=priorContractId&&read.Contract.Status=="DRAFT")||(read.Contract.Id==priorContractId&&!read.Contract.IsCurrent),
   "resend"=>read=>(read.Delivery?.AttemptCount??0)>priorAttempts,
   _=>_=>false
  };
  return Execute(action,predicate,key=>api.WriteAsync(d.Contract.Id,action,input,key),action=="export"?"Đã lưu PDF cố định để ký bên ngoài.":"Đã ghi nhận thao tác; kết quả email được theo dõi riêng.");
 }
 public Task RejectAsync()
 {
  if(!CanPending||Detail is null)return Task.CompletedTask;
  if(string.IsNullOrWhiteSpace(RejectionReason)){Message="Bắt buộc lý do khách từ chối ký.";return Task.CompletedTask;}
  if(RejectionReason.Length>4000){Message="Reason: Lý do từ chối tối đa 4000 ký tự.";return Task.CompletedTask;}
  var contractId=Detail.Contract.Id;
  var rowVersion=Detail.Contract.RowVersion;
  var reason=RejectionReason.Trim();
  return Execute(
   "reject",
   d=>d.Contract.Status is "REJECTED" or "CANCELLED",
   key=>api.WriteAsync(contractId,"reject",new ContractRejectionInput(rowVersion,reason),key),
   "Đã ghi nhận khách từ chối ký.");
 }
 public async Task SignAsync(DateTimeOffset completed,bool confirmed)
 {
  if(IsBusy)return;
  void Invalid(string text){SigningHasError=true;SigningFeedback=Message=text;}
  if(OutcomeUnknown){Invalid("Kết quả thao tác trước chưa rõ. Bấm Tải lại trạng thái để kiểm tra trước khi ghi nhận ký.");return;}
  if(!CanPending||Detail is null){Invalid("Chỉ ghi nhận ký cho hợp đồng chờ ký còn hiện hành. Bấm Tải lại trạng thái để kiểm tra.");return;}
  if(!confirmed){Invalid("Cần tick xác nhận đã kiểm tra đầy đủ trang và chữ ký trước khi ghi nhận.");return;}
  if(!Files.Any(f=>f.Purpose=="SIGNED_EVIDENCE")){Invalid("Chưa có bằng chứng đã ký. Bấm Thêm bằng chứng để tải PDF/JPG/PNG; PDF xuất để ký không được tính là bản đã ký.");return;}
  if(completed>_clock.GetUtcNow()){Invalid("CompletedSigningAt: Thời điểm hoàn tất ký không được ở tương lai.");return;}
  var detail=Detail;SigningHasError=false;SigningFeedback="Đang kiểm tra bằng chứng và ghi nhận kết quả ký…";
  await Execute(
   "sign",
   d=>d.Contract.Status=="ACTIVE",
   async key=>
   {
    var result=await api.WriteAsync(detail.Contract.Id,"sign",new ContractSigningInput(detail.Contract.RowVersion,completed,confirmed),key);
    if(result.Contract.Status!="ACTIVE")throw new AuthenticationApiException("Máy chủ chưa xác nhận hợp đồng ACTIVE; cần tải lại trạng thái trước khi thử lại.",System.Net.HttpStatusCode.BadGateway){OutcomeUnknown=true};
    return result;
   },
   "Đã ghi nhận ký. ACTIVE và công việc email đã lưu; xem kết quả email riêng.");
  SigningHasError=OutcomeUnknown||Detail?.Contract.Status!="ACTIVE";SigningFeedback=Message;
 }
 public Task UploadAsync(string name,string mime,byte[] bytes)
 {
  if(!CanPending||Detail is null)return Task.CompletedTask;
  if(Limits is not {} limits){Message="Chưa tải được giới hạn bằng chứng từ server; chưa thể upload.";return Task.CompletedTask;}
  if(!ContractTermsValidation.IsEvidenceName(name)){Message="Files: Tên file không hợp lệ; không chứa đường dẫn hoặc tên thiết bị.";return Task.CompletedTask;}
  var extension=System.IO.Path.GetExtension(name).ToLowerInvariant();
  var expected=extension switch{".pdf"=>"application/pdf",".png"=>"image/png",".jpg" or ".jpeg"=>"image/jpeg",_=>""};
  if(expected==""||!string.Equals(expected,mime,StringComparison.OrdinalIgnoreCase)){Message="Files: Chỉ nhận PDF/JPG/PNG có loại nội dung phù hợp.";return Task.CompletedTask;}
  var evidence=Files.Where(f=>f.Purpose=="SIGNED_EVIDENCE").ToArray();
  if(bytes.Length==0||bytes.LongLength>limits.MaxFileBytes){Message=$"Files: File phải có nội dung và không vượt {limits.MaxFileBytes:N0} byte.";return Task.CompletedTask;}
  if(evidence.Length>=limits.MaxFiles||evidence.Sum(f=>f.ByteLength)+bytes.LongLength>limits.MaxTotalBytes){Message="Files: Vượt số file hoặc tổng dung lượng bằng chứng cho hợp đồng.";return Task.CompletedTask;}
  var contractId=Detail.Contract.Id;
  var rowVersion=Detail.Contract.RowVersion;
  var priorMaxFileId=Detail.Files.Count==0?0L:Detail.Files.Max(f=>f.Id);
  var expectedLength=bytes.LongLength;
  return Execute(
   "evidence",
   d=>d.Files.Any(f=>f.Purpose=="SIGNED_EVIDENCE"&&string.Equals(f.Name,name,StringComparison.Ordinal)&&f.ByteLength==expectedLength&&f.Id>priorMaxFileId),
   key=>api.UploadAsync(contractId,rowVersion,name,mime,bytes,key),
   "Đã lưu bằng chứng; chưa tự ACTIVE.");
 }
 public Task DeleteAsync(long fileId)
 {
  if(!CanPending||Detail is null||!EvidenceFiles.Any(f=>f.Id==fileId))return Task.CompletedTask;
  var contractId=Detail.Contract.Id;
  var rowVersion=Detail.Contract.RowVersion;
  return Execute(
   $"evidence/{fileId}/delete",
   d=>d.Files.All(f=>f.Id!=fileId),
   key=>api.WriteAsync(contractId,$"evidence/{fileId}/delete",new ContractVersionInput(rowVersion),key),
   "Đã bỏ file khỏi bộ bằng chứng.");
 }
 public Task ReorderAsync(IReadOnlyList<long> ids)
 {
  if(!CanPending||Detail is null)return Task.CompletedTask;
  var contractId=Detail.Contract.Id;
  var rowVersion=Detail.Contract.RowVersion;
  var expectedOrder=ids.ToArray();
  return Execute(
   "evidence/order",
   d=>d.Files.Where(f=>f.Purpose=="SIGNED_EVIDENCE").OrderBy(f=>f.Position).Select(f=>f.Id).SequenceEqual(expectedOrder),
   key=>api.WriteAsync(contractId,"evidence/order",new ContractFileOrderInput(rowVersion,expectedOrder),key),
   "Đã lưu thứ tự bằng chứng.");
 }
 public async Task<byte[]> DownloadAsync(ContractFileInfo file)
 {
  if(IsStaff||IsBusy||Detail is null||!ContainsDocument(file))throw new InvalidOperationException("Chọn file thuộc hợp đồng trước khi tải.");
  IsBusy=true;
  try{return await api.DownloadAsync(Detail.Contract.Id,file.Id);}finally{IsBusy=false;}
 }
 public async Task ReadDepositAsync(){if(Detail is null||IsBusy)return;try{DepositSummary="Trạng thái cọc từ module thanh toán: "+await api.DepositAsync(Detail.Contract.Id);}catch(Exception e){DepositSummary="Chưa xác minh: "+e.Message;}}
 public async Task CheckDepositAsync()
 {
  if(IsStaff||Detail is null||IsBusy)return;
  IsBusy=true;DepositSummary="Đang kiểm tra kết quả cọc với VNPay…";
  try{DepositSummary="Kết quả kiểm tra cọc: "+await api.CheckDepositAsync(Detail.Contract.Id);}
  catch(Exception e){DepositSummary="Chưa xác minh: "+e.Message;}
  finally{IsBusy=false;}
 }
}
