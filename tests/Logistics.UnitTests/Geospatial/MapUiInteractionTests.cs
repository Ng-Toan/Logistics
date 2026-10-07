using System.Text.Json;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Geospatial;
namespace Logistics.UnitTests.Geospatial;
public class MapUiInteractionTests
{
    private static MapUiAction Draft(MapTestViewModel vm, string action, string? name = null, string? kind = null, long sequence = 0) =>
        new(action, Guid.NewGuid(), vm.Preview!.Id, vm.MapSnapshot.DraftRevision, sequence, name, kind);
    [Fact]
    public async Task DraftRequiresExplicitKindAndNameThenAddsOnceAndOpensAddedPopup()
    {
        using var vm = new MapTestViewModel(new Fake());
        vm.MapPickEnabled = true; vm.SelectMapPoint(MapTestViewModelTests.BenThanh.Coordinate);
        Assert.Null(vm.MapSnapshot.DraftKind);
        await vm.HandleMapActionAsync(Draft(vm,"draft-add","   ","Pickup")); Assert.Empty(vm.Points); Assert.NotEmpty(vm.MapSnapshot.DraftError);
        await vm.HandleMapActionAsync(Draft(vm,"draft-add","Tên",null)); Assert.Empty(vm.Points);
        var add = Draft(vm,"draft-add","  Điểm mới  ","Delivery");
        await vm.HandleMapActionAsync(add); await vm.HandleMapActionAsync(add);
        var point = Assert.Single(vm.Deliveries); Assert.Equal("Điểm mới",point.Name); Assert.Null(point.ProviderAddress);
        Assert.Null(vm.Preview); Assert.False(vm.MapPickEnabled); Assert.Equal(point.Id,vm.MapSnapshot.PopupPointId);
    }
    [Fact]
    public async Task StaleRevisionOldDraftAndOutOfOrderEditsCannotMutateCurrentDraft()
    {
        using var vm = new MapTestViewModel(new Fake());
        vm.SelectedResult=MapTestViewModelTests.BenThanh;
        var old=Draft(vm,"draft-cancel"); var wrong=Draft(vm,"draft-add","Sai","Pickup") with {Revision=999};
        await vm.HandleMapActionAsync(wrong); Assert.Empty(vm.Points);
        vm.SelectedResult=MapTestViewModelTests.DiAn;
        var current=vm.Preview!.Id;
        await vm.HandleMapActionAsync(old); Assert.Equal(current,vm.Preview!.Id);
        await vm.HandleMapActionAsync(Draft(vm,"draft-update","Mới","Delivery",2));
        await vm.HandleMapActionAsync(Draft(vm,"draft-update","Cũ","Pickup",1));
        Assert.Equal("Mới",vm.PreviewName); Assert.Equal("Delivery",vm.MapSnapshot.DraftKind); Assert.Equal(2,vm.MapSnapshot.DraftEditSequence);
        await vm.HandleMapActionAsync(Draft(vm,"draft-cancel")); Assert.Null(vm.Preview);
    }
    [Fact]
    public async Task AreaCompletionPreservesDraftInputsAndAddedPointKeepsValidation()
    {
        var pending = new TaskCompletionSource<ServiceAreaResponse>(); var api=new Fake {Area=(_,_)=>pending.Task};
        using var vm = new MapTestViewModel(api); vm.SelectedResult=MapTestViewModelTests.BenThanh; var validation=vm.PendingAreaValidation;
        await vm.HandleMapActionAsync(Draft(vm,"draft-update","Đang nhập","Pickup",1)); var revision=vm.MapSnapshot.DraftRevision;
        pending.SetResult(new(MapTestViewModelTests.BenThanh.Coordinate,true,null,"2020")); await validation;
        Assert.Equal("Đang nhập",vm.MapSnapshot.Preview!.Name); Assert.Equal("Pickup",vm.MapSnapshot.DraftKind); Assert.Equal(revision,vm.MapSnapshot.DraftRevision);
        await vm.HandleMapActionAsync(Draft(vm,"draft-add","Đang nhập","Pickup")); Assert.Equal(ServiceAreaState.Inside,vm.Pickups[0].Area);
    }
    [Fact]
    public async Task PointActionsValidateIdsRenameWithoutRerouteAndDeleteCancelsRoute()
    {
        var api=new Fake(); using var vm=new MapTestViewModel(api);
        vm.SelectedResult=MapTestViewModelTests.BenThanh; vm.AddPoint(MapPointKind.Pickup); var a=vm.SelectedPoint!;
        vm.SelectedResult=MapTestViewModelTests.DiAn; vm.AddPoint(MapPointKind.Delivery); var b=vm.SelectedPoint!;
        await vm.CalculateRouteAsync(); var route=vm.RouteResult;
        await vm.HandleMapActionAsync(new("rename",Guid.NewGuid(),a.Id,Name:"  Tên mới  "));
        Assert.Equal("Tên mới",a.Name); Assert.Same(route,vm.RouteResult); Assert.Equal(1,api.RouteCalls); Assert.Equal(2,api.AreaCalls);
        Assert.Equal(MapTestViewModelTests.BenThanh.DisplayName,a.ProviderAddress);
        await vm.HandleMapActionAsync(new("rename",Guid.NewGuid(),a.Id,Name:"  ")); Assert.Equal("Tên mới",a.Name); Assert.NotEmpty(vm.MapSnapshot.PointError);
        await vm.HandleMapActionAsync(new("delete",Guid.NewGuid(),Guid.NewGuid())); Assert.Equal(2,vm.Points.Count());
        await vm.HandleMapActionAsync(new("delete",Guid.NewGuid(),a.Id)); Assert.Null(vm.RouteResult); Assert.Empty(vm.Pickups); Assert.Equal(b.Id,vm.Deliveries.Single().Id);
    }
    [Fact]
    public async Task DuplicateCoordinateAddClosesDraftAndOpeningPointDiscardsOtherDraft()
    {
        using var vm=new MapTestViewModel(new Fake());
        vm.SelectedResult=MapTestViewModelTests.BenThanh; vm.AddPoint(MapPointKind.Pickup); var id=vm.Pickups[0].Id;
        vm.SelectedResult=MapTestViewModelTests.BenThanh; await vm.HandleMapActionAsync(Draft(vm,"draft-add","Trùng","Pickup"));
        Assert.Single(vm.Pickups); Assert.Null(vm.Preview); Assert.Equal(id,vm.MapSnapshot.PopupPointId);
        vm.SelectedResult=MapTestViewModelTests.DiAn; await vm.HandleMapActionAsync(new("point-open",Guid.NewGuid(),id));
        Assert.Null(vm.Preview); Assert.Equal(id,vm.SelectedPoint!.Id);
    }
    [Fact]
    public void ParserRejectsForeignOriginBadIdsKindsTypesAndRevisions()
    {
        var id=Guid.NewGuid(); var actionId=Guid.NewGuid();
        string Json(object value)=>JsonSerializer.Serialize(value);
        var good=Json(new {type="action",action="draft-add",actionId,id,revision=1,name="Tên",kind="Pickup"});
        Assert.True(MapUiActionParser.TryParse(MapTileOptions.Origin+"/index.html",good,out _));
        Assert.False(MapUiActionParser.TryParse("https://evil.test/index.html",good,out _));
        foreach(var bad in new[] {
            Json(new {type="action",action="delete",actionId,id="L1"}),
            Json(new {type="action",action="draft-add",actionId,id,revision=0,name="Tên",kind="Pickup"}),
            Json(new {type="action",action="draft-add",actionId,id,revision=1,name="Tên",kind="Other"}),
            Json(new {type="action",action="draft-add",actionId,id,revision="1",name="Tên",kind="Pickup"}),
            Json(new {type="action",action="unknown",actionId,id}),"[]","{"})
            Assert.False(MapUiActionParser.TryParse(MapTileOptions.Origin+"/index.html",bad,out _));
    }
    private sealed class Fake : IGeoApiClient
    {
        public int AreaCalls,RouteCalls;
        public Func<CoordinateDto,CancellationToken,Task<ServiceAreaResponse>> Area=(p,_)=>Task.FromResult(new ServiceAreaResponse(p,true,null,"2020"));
        public Task<GeocodeResponse> GeocodeAsync(GeocodeRequest r,CancellationToken t)=>Task.FromResult(new GeocodeResponse([]));
        public Task<ServiceAreaResponse> ValidateServiceAreaAsync(CoordinateDto p,CancellationToken t){AreaCalls++;return Area(p,t);}
        public Task<RouteResponse> CalculateRouteAsync(RouteRequest r,CancellationToken t){RouteCalls++;return Task.FromResult(MapRoutingTests.Route);}
    }
}