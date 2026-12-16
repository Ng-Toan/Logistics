using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Tests;

// Entirely in-memory: exercises the UI's API boundaries, never production configuration or storage.
internal sealed class RedeliveryFixtureApi : ITripApiClient
{
    internal IReadOnlyList<RedeliveryRecord> Records=[];
    internal Func<bool,AdminHandoverInput,CancellationToken,Task<ExecutionProgress>>? AdminRecord;
    internal Func<CancellationToken,Task<ExecutionFile>>? AdminUpload;
    public Task<IReadOnlyList<RedeliveryRecord>> RedeliveryRecordsAsync(CancellationToken token=default)=>Task.FromResult(Records);
    public Task<ExecutionProgress> AdminHandoverAsync(long id,bool prepare,AdminHandoverInput input,CancellationToken token=default)=>AdminRecord!(prepare,input,token);
    public Task<ExecutionFile> AdminHandoverEvidenceAsync(long id,string name,string mime,byte[] bytes,CancellationToken token=default)=>AdminUpload!(token);
    internal List<WarehouseSource> Sources = [
        new(1,2,1,"TRIP-000023",11,"REQ-000011","Công ty An Bình","LOT-000001","Thùng hàng", "thùng",20,50,5,10,"Confirmed","128 Nguyễn Văn Linh, phường Tân Phong, Quận 7, TP. Hồ Chí Minh",[new(21,"REQ-000021","Draft",null,5,10)],11,"REQ-000011",31,"CON-000031"),
        new(2,3,2,"TRIP-000024",12,"REQ-000012","Công ty Minh Anh","LOT-000002","Bao hàng","bao",2,2,2,2,"Confirmed","Khu công nghệ cao, TP. Thủ Đức",[new(22,"REQ-000022","ReadyForDispatch",null,2,2)]),
        new(3,4,3,"TRIP-000025",13,"REQ-000013","Công ty Hòa Phát","LOT-000003","Vật tư","kiện",2.5m,null,0,0,"Confirmed","Kho Bình Tân, TP. Hồ Chí Minh",[]),
        new(4,5,4,"TRIP-000026",14,"REQ-000014","Công ty Việt An","LOT-000004","Thiết bị","thùng",10,20,0,0,"HandedOver","Cổng số 3, Khu công nghiệp Sóng Thần, Bình Dương",[]),
        new(5,6,1,"TRIP-000023",11,"REQ-000011","Công ty An Bình","LOT-000005","Phụ kiện","hộp",3.125m,6.25m,0,0,"Confirmed","128 Nguyễn Văn Linh, Quận 7",[])
    ];
    internal RedeliverySaved Saved=new(23,"REQ-000023","Draft",1,[new(1,2,15,40,1.5m)]);
    internal CreateRedelivery? LastCreate;
    internal int CreateCalls;
    internal Func<CancellationToken,Task<IReadOnlyList<WarehouseSource>>>? Load;
    internal Func<Task<RedeliverySaved>>? Create;
    internal bool HasTrip;
    internal int CompletionReads,CompletionWrites,ExecutionReads,TripCreates;
    internal readonly List<CancellationToken> CompletionTokens=[];
    internal ExecutionCommand? LastCompletion;
    internal CancellationToken LastWriteToken,LastTripWriteToken;
    internal Func<CancellationToken,Task<TripCompletionCheck>>? ReadCompletion,WriteCompletion;
    internal Func<CancellationToken,Task<ExecutionProgress>>? ReadExecution;
    internal Func<CreateTripRequest,CancellationToken,Task<TripDetailResponse>>? TripCreate;
    internal Func<CancellationToken,Task<IReadOnlyList<TripSummaryResponse>>>? Trips;
    internal Func<CancellationToken,Task<RedeliverySaved>>? ReadRecord;
    internal Func<CancellationToken,Task<IReadOnlyList<EligibleTripRequestResponse>>>? ReadEligible;
    internal Func<long,CancellationToken,Task<TripCreatePreviewResponse>>? ReadPreview;
    internal int RecordReads,EligibleReads,PreviewReads,TripListReads;
    internal TripSummaryResponse Trip=>new(30,"TRIP-000030",Saved.RequestId,Saved.RequestCode,"An Bình","WaitingAssignment",TripWorkflowFixtureApi.Start,TripWorkflowFixtureApi.Start.AddHours(1),1,1,1);
    internal TripCompletionCheck Check=>new(30,7,"Partial","Fixture hiện tại",TripWorkflowFixtureApi.Start,null,null,[]);
    public Task<TripCompletionCheck> CompletionAsync(long id,CancellationToken token=default)
    {CompletionReads++;CompletionTokens.Add(token);return ReadCompletion?.Invoke(token)??Task.FromResult(Check);}
    public Task<TripCompletionCheck> CompleteAsync(long id,ExecutionCommand input,CancellationToken token=default)
    {CompletionWrites++;LastCompletion=input;LastWriteToken=token;return WriteCompletion?.Invoke(token)??Task.FromResult(Check with{CompletedAt=TripWorkflowFixtureApi.Start});}
    public Task<ExecutionProgress> ExecutionAsync(long id,CancellationToken token=default)
    {ExecutionReads++;return ReadExecution?.Invoke(token)??new TripWorkflowFixtureApi().ExecutionAsync(id,token);}
    public Task<IReadOnlyList<WarehouseSource>> WarehouseSourcesAsync(CancellationToken token=default)=>Load?.Invoke(token)??Task.FromResult<IReadOnlyList<WarehouseSource>>(Sources.ToArray());
    public Task<RedeliverySaved> CreateRedeliveryAsync(CreateRedelivery input,CancellationToken token=default)
    {
        CreateCalls++;LastCreate=input;if(Create!=null)return Create();
        Saved=Saved with{Items=input.Items};
        foreach(var line in input.Items) {var i=Sources.FindIndex(s=>s.ItemId==line.SourceItemId);var s=Sources[i];Sources[i]=s with{ReservedQuantity=s.ReservedQuantity+line.Quantity,ReservedWeightKg=s.ReservedWeightKg+line.WeightKg,Children=[..s.Children,new(Saved.RequestId,Saved.RequestCode,Saved.Status,null,line.Quantity,line.WeightKg)]};}
        return Task.FromResult(Saved);
    }
    public Task<RedeliverySaved> GetRequestForRedeliveryAsync(long id,CancellationToken token=default)
    {RecordReads++;return ReadRecord?.Invoke(token)??Task.FromResult(Saved);}
    internal RedeliveryAction? LastReady;
    public Task<RedeliverySaved> ReadyRedeliveryAsync(long id,RedeliveryAction input,CancellationToken token=default)
    {LastReady=input;return Task.FromResult(Saved=Saved with{Status="ReadyForDispatch",RowVersion=Saved.RowVersion+1,OriginalStockConfirmed=true});}
    public Task<RedeliverySaved> CancelRedeliveryAsync(long id,RedeliveryAction input,CancellationToken token=default)
    {
        foreach(var line in Saved.Items??[]) {var i=Sources.FindIndex(s=>s.ItemId==line.SourceItemId);var s=Sources[i];Sources[i]=s with{ReservedQuantity=s.ReservedQuantity-line.Quantity,ReservedWeightKg=s.ReservedWeightKg-line.WeightKg};}
        return Task.FromResult(Saved=Saved with{Status="Cancelled",RowVersion=Saved.RowVersion+1});
    }
    public Task<RedeliverySaved> ResizeRedeliveryAsync(long id,ResizeRedelivery input,CancellationToken token=default)=>Task.FromResult(Saved=Saved with{Items=input.Items,RowVersion=Saved.RowVersion+1});
    public Task MeasureSourceAsync(long id,WarehouseWeightMeasurement input,CancellationToken token=default)
    {var i=Sources.FindIndex(s=>s.ItemId==id);Sources[i]=Sources[i] with{WeightKg=input.WeightKg,RowVersion=Sources[i].RowVersion+1};return Task.CompletedTask;}
    public Task<IReadOnlyList<TripSummaryResponse>> ListAsync(CancellationToken token=default)
    {TripListReads++;return Trips?.Invoke(token)??Task.FromResult<IReadOnlyList<TripSummaryResponse>>(HasTrip?[Trip]:[]);}
    public Task<IReadOnlyList<EligibleTripRequestResponse>> EligibleRequestsAsync(CancellationToken token=default)
    {EligibleReads++;return ReadEligible?.Invoke(token)??Task.FromResult<IReadOnlyList<EligibleTripRequestResponse>>([new(Saved.RequestId,Saved.RequestCode,"An Bình",null,null,40,1.5m)]);}
    public Task<TripCreatePreviewResponse> PreviewAsync(long id,CancellationToken token=default)
    {PreviewReads++;return ReadPreview?.Invoke(id,token)??Task.FromResult(new TripCreatePreviewResponse(id,Saved.RequestCode,"An Bình",null,null,40,1.5m,[],[]));}
    public Task<TripDetailResponse> GetAsync(long id,CancellationToken token=default)=>HasTrip&&id==30?Task.FromResult(new TripDetailResponse(Trip,null,null,[],[],true)):new TripWorkflowFixtureApi().GetAsync(id,token);
    public Task<TripDetailResponse> CreateAsync(CreateTripRequest input,CancellationToken token=default)
    {TripCreates++;LastTripWriteToken=token;if(TripCreate!=null)return TripCreate(input,token);HasTrip=true;return Task.FromResult(new TripDetailResponse(Trip,null,null,[],[],true));}
    public Task<TripDetailResponse> UpdateTimeAsync(long id,UpdateTripTimeRequest input,CancellationToken token=default)=>throw new NotSupportedException();
}
