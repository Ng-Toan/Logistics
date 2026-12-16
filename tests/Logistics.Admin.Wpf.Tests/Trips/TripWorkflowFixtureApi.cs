using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Tests;

// Synthetic API responses for workflow/visual tests. No routing or eligibility rules live in WPF.
internal sealed class TripWorkflowFixtureApi : ITripApiClient
{
    public Task<TripCompletionCheck> CompletionAsync(long id,CancellationToken token=default)=>Task.FromResult(new TripCompletionCheck(id,Version,"Partial","Nguyễn Minh An",Start.AddHours(1),null,null,[]));
    public Task<TripFailureCheck> FailureCheckAsync(long id,CancellationToken token=default)=>Task.FromResult(new TripFailureCheck(id,Version,Detail(id).Trip.Status,null,null,null,[],["Chuyến cần báo cáo Không thể tiếp tục của chính chuyến này."]));
    public Task<ExecutionProgress> ExecutionAsync(long id,CancellationToken token=default)=>Task.FromResult(new ExecutionProgress(id,"TRIP-000023","Công ty An Bình","AwaitingReconciliation",Version,Start,Start.AddHours(1),Start,Start.AddMinutes(50),Start.AddHours(1),[
        new(11,"Pickup","Partial","Điểm lấy Tân Bình","Liên hệ lấy","0901234567",10.7m,106.6m,Start,Start,Start.AddMinutes(20),false,[new(1,"LOT-01","Thùng hàng","thùng",100,100,80,80,60,60,80,80,"Nguồn chỉ có 80 thùng")],[new(1,"Ảnh lấy hàng.png","image/png",100,"fixture")]),
        new(12,"Delivery","Partial","Điểm giao Quận 7","Liên hệ giao","0901234567",10.7m,106.7m,Start.AddMinutes(30),Start.AddMinutes(30),Start.AddMinutes(50),false,[new(1,"LOT-01","Thùng hàng","thùng",100,100,80,80,60,60,60,60,"Bàn giao 20 thùng còn lại về công ty")],[new(2,"Ảnh giao hàng.png","image/png",100,"fixture")])],
        new(1,"Confirmed","Kho công ty",10.9m,106.7m,Start.AddMinutes(55),Start.AddHours(1),Start.AddHours(2),[new(1,20,20,"Giao bổ sung theo yêu cầu")],[new(3,"Ảnh bàn giao Kho.png","image/png",100,"fixture")]),"Kho công ty",10.9m,106.7m,"Fixture",false,false,null,DeliveryOutcome:"Partial"));
    public Task<IReadOnlyList<WarehouseSource>> WarehouseSourcesAsync(CancellationToken token=default)=>Task.FromResult<IReadOnlyList<WarehouseSource>>([
        new(1,2,1,"TRIP-000023",11,"REQ-000011","Công ty An Bình","LOT-01","Thùng hàng", "thùng",20,20,5,5,"Confirmed","Điểm giao Quận 7",[new(21,"REQ-000021","Draft",null,5,5)],11,"REQ-000011",31,"HD-FIXTURE-000031"),
        new(2,3,2,"TRIP-000024",12,"REQ-000012","Công ty Minh Anh","LOT-02","Bao hàng","bao",10,50,0,0,"HandedOver","Điểm giao Thủ Đức",[])]);
    internal static readonly DateTimeOffset Start=DateTimeOffset.Parse("2030-01-07T13:00:00+07:00");
    public long Version=7;
    public bool SavedPlan=true, CurrentPlan=true, Assigned;
    public bool ListError { get; set; }
    public List<string> Calls {get;}=[];
    public Func<long,Task<TripDetailResponse>>? GetOverride;
    public Func<long,Task<PlanningResult>>? PreviewOverride;
    public Func<Task>? AssignOverride;
    public ApplyTripPlanInput? LastPlan;
    public (long Trip,long Driver,long Version,string Basis)? LastAssignment;
    public PlanningResult Plan(long id) => new("Calculated",$"basis-{id}",[],
        [new(11,"Pickup",100,1200,Start,Start,Start.AddMinutes(20)),new(12,"Delivery",100,1200,Start.AddMinutes(30),Start.AddMinutes(30),Start.AddMinutes(50))],[new(11,12,1000,600)],"fixture",600,2400,1800,
        Start,Start.AddMinutes(50),Start.AddMinutes(80),Start.AddMinutes(50),0);
    public TripDetailResponse Detail(long id) => new(new(id,id==1 ? "TRIP-000023" : id==2 ? "TRP-7A2F8C239E764CA8A6DE0123" : $"TRIP-{id:000000}",10+id,$"REQ-{id:000000}",id==2 ? "Khách hàng có mã lịch sử" : "Công ty Vận tải An Bình",
        id switch { 3=>"InProgress",4=>"Paused",5=>"AwaitingReconciliation",6=>"Completed",_=>Assigned && id==1 ? "Assigned" : "WaitingAssignment" },Start,Start.AddHours(3),Version,1,1,
        SavedPlan && id!=2 ? Start : null,SavedPlan && id!=2 ? Start.AddMinutes(50) : null,SavedPlan && id!=2 ? Start.AddMinutes(80) : null,
        Assigned && id==1 ? 42 : null,Assigned && id==1 ? "Nguyễn Minh An" : null),Start,Start.AddMinutes(50),
        [new(1,11,"Pickup",1,"Kho Tân Bình · Cổng số 2","Kho nhận","0901234567",null,null,""),new(2,12,"Delivery",2,"Trung tâm phân phối Thủ Đức","Bên nhận","0901234567",null,null,"")],
        [new(1,"LOT-1","Thùng hàng tổng hợp",10,"kiện",100,3,11,12)],!Assigned || id!=1);
    public Task<IReadOnlyList<EligibleTripRequestResponse>> EligibleRequestsAsync(CancellationToken token=default)=>Task.FromResult<IReadOnlyList<EligibleTripRequestResponse>>([]);
    public Task<TripCreatePreviewResponse> PreviewAsync(long requestId,CancellationToken token=default)=>throw new NotSupportedException();
    public Task<IReadOnlyList<TripSummaryResponse>> ListAsync(CancellationToken token=default)
    {
        Calls.Add("list");
        if(ListError)throw new AuthenticationApiException("Không thể kết nối tới API Logistics.");
        return Task.FromResult<IReadOnlyList<TripSummaryResponse>>([Detail(1).Trip,
            Detail(2).Trip with {TripCode="TRP-7A2F8C239E764CA8A6DE0123",CustomerName="Khách hàng có mã lịch sử",ExecutionStartAt=null,ExecutionCompletionAt=null,OccupiedUntil=null,Status="WaitingAssignment",CurrentDriverId=null,CurrentDriverName=null},
            Detail(3).Trip with {TripCode="TRIP-1000000",Status="InProgress",CurrentDriverName="Trần Quốc Nam",CurrentDriverId=43},
            Detail(4).Trip with {Status="Paused"},Detail(5).Trip with {Status="AwaitingReconciliation"},Detail(6).Trip with {Status="Completed"}]);
    }
    public Task<TripDetailResponse> GetAsync(long id,CancellationToken token=default)
    {Calls.Add($"get:{id}"); return GetOverride?.Invoke(id) ?? Task.FromResult(Detail(id));}
    public Task<TripDetailResponse> CreateAsync(CreateTripRequest input,CancellationToken token=default)=>throw new NotSupportedException();
    public Task<TripDetailResponse> UpdateTimeAsync(long id,UpdateTripTimeRequest input,CancellationToken token=default)
    {Version++;SavedPlan=false;return Task.FromResult(Detail(id));}
    public Task<PlanningResult> PlanningPreviewAsync(long id,CancellationToken token=default)
    {Calls.Add($"preview:{id}");return PreviewOverride?.Invoke(id) ?? Task.FromResult(Plan(id));}
    public Task<TripPlanningReadResponse> PlanningAsync(long id,CancellationToken token=default)
    {Calls.Add($"plan:{id}"); return Task.FromResult(new TripPlanningReadResponse(Version,SavedPlan && id!=2 ? Plan(id) : null,CurrentPlan && SavedPlan && id!=2,SavedPlan && id!=2 ? [] : [new("PlanMissing","Chưa có kế hoạch tính toán.")]));}
    public Task<PlanningResult> ApplyPlanningAsync(long id,ApplyTripPlanInput input,CancellationToken token=default)
    {Calls.Add($"save:{id}");LastPlan=input;Version++;SavedPlan=CurrentPlan=true;return Task.FromResult(Plan(id));}
    public Task<IReadOnlyList<DriverPlanningResult>> CandidatesAsync(long id,CancellationToken token=default)
    {
        Calls.Add($"candidates:{id}");
        return Task.FromResult<IReadOnlyList<DriverPlanningResult>>([
            new(42,"DRV-000042","Nguyễn Minh An",1,"Xe tải 2,5 tấn",SavedPlan && id!=2 ? "Eligible" : "InsufficientData",SavedPlan && id!=2 ? [] : [new("PlanMissing","Cần lưu kế hoạch hiện hành trước khi kết luận phân công.")],11,
                [new(9,"Previous",7200,10800,"ActualCompletion",Start.AddHours(-3),90,10.81m,106.69m,"TRIP-000005","Completed","Passed",Start,0)],Start.AddHours(-7),Start.AddHours(1),"Morning",Explanation(SavedPlan && id!=2 ? "Passed" : "InsufficientData","Kế hoạch hiện hành", "Plan"),ChainBasis:"synthetic-chain"),
            new(43,"DRV-000043","Trần Quốc Nam",1,"Xe tải 2,5 tấn","Ineligible",[new("WeightCapacity","Khối lượng 3000 kg / tối đa 2500 kg: vượt 500 kg.")],null,[],Conditions:Explanation("Failed","Khối lượng 3000 kg / tối đa 2500 kg: vượt 500 kg.","WeightCapacity",true),ChainBasis:"synthetic-chain"),
            new(44,"DRV-000044","Lê Hải Bình",2,"Xe tải nhỏ","InsufficientData",[new("ConnectionProvider","Chưa có tuyến nối tiếp hợp lệ để kết luận.")],null,[],Conditions:Explanation("InsufficientData","Dịch vụ tuyến chưa cung cấp kết quả.","Connections"),ChainBasis:"synthetic-chain")]);
    }
    internal static IReadOnlyList<DriverCondition> Explanation(string outcome,string message,string code,bool mixed=false)
    {
        var checks=new[]{"AccountRole","AccountStatus","PasswordChange","Employment","Vehicle","WeightCapacity","License","Shift","Plan","Connections","RequestStatus","RequestApproval","ContractDeposit","TripState"}
            .Select(c=>new DriverCondition(c,c==code ? outcome : "Passed",c==code ? message : c switch {
                "AccountRole"=>"Tài khoản có vai trò tài xế.","AccountStatus"=>"Tài khoản đang hoạt động.","PasswordChange"=>"Tài khoản đã hoàn tất yêu cầu đổi mật khẩu.",
                "Employment"=>"Tài xế đang làm việc.","Vehicle"=>"Loại xe đang hoạt động.","WeightCapacity"=>"Khối lượng 100 kg / tối đa 2.500 kg: đáp ứng.",
                "License"=>"Giấy phép còn hạn đến sau khi hoàn tất chuyến.",
                "Shift"=>"Ca công bố 06:00–14:00 bao phủ thực hiện 13:00–13:50; chưa gồm dự phòng.","Plan"=>"Kế hoạch đã lưu còn hiện hành.",
                "Connections"=>"Kết quả di chuyển nối tiếp được trình bày theo từng chuyến liên quan.","RequestStatus"=>"Yêu cầu sẵn sàng điều phối.",
                "RequestApproval"=>"Yêu cầu đã được duyệt.","ContractDeposit"=>"Hợp đồng/cọc đáp ứng điều kiện phân công.","TripState"=>"Chuyến đang chờ phân công.",_=>"Đã kiểm tra điều kiện."},"Kiểm tra chức năng phụ trách.",[],[])).ToList();
        if(code=="WeightCapacity")checks[5]=checks[5] with {Values=[new("Khối lượng",3000,2500,"kg")]};
        if(mixed)checks.Add(new("OtherPlanMissing","InsufficientData","Chuyến TRP-HISTORY thiếu kế hoạch đã lưu; chưa kiểm được nối tiếp.","Mở chuyến liên quan và lập lại kế hoạch.",[],[new("Trip",9,"TRP-HISTORY","Assigned")]));
        return checks;
    }
    public Task<IReadOnlyList<TripAssignmentHistory>> AssignmentHistoryAsync(long id,CancellationToken token=default)
    {Calls.Add($"history:{id}"); return Task.FromResult<IReadOnlyList<TripAssignmentHistory>>(Assigned && id==1 ? [new(80,42,"Nguyễn Minh An",Start.AddDays(-1),true)] : []);}
    public async Task AssignAsync(long id,long driverId,long rowVersion,string basis,CancellationToken token=default)
    {
        Calls.Add($"assign:{id}");LastAssignment=(id,driverId,rowVersion,basis);
        if(AssignOverride is { } run)await run();
        Assigned=true;Version++;
    }
}
