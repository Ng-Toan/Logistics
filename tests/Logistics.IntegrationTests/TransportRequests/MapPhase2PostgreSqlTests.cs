using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.TransportRequests;
using Logistics.Infrastructure.TransportRequests;

namespace Logistics.IntegrationTests.TransportRequests;

public sealed partial class TransportRequestPostgreSqlTests
{
    [Log21PostgreSqlFact]
    public async Task Phase2Sample_SaveReadMoveConfirmSaveSubmit_PreservesIdsWindowsNotesLinksAndVersion()
    {
        // Same dedicated DB opt-in and read-only schema checks as the existing LOG21 suite.
        var customer=await Customer();var seed=Input(customer);var first=seed.Stops[0];var delivery=CopyStop(seed.Stops[1],3);
        var second=CopyStop(first,2);second=new RequestStopInput
        {
            ClientKey=Guid.NewGuid(),StopType="PICKUP",SequenceNumber=2,ContactName=second.ContactName,ContactPhone=second.ContactPhone,
            Address="Kho thứ hai, cổng 6, địa chỉ tổng hợp dài để kiểm lưu và đọc lại",Latitude=10.78m,Longitude=106.7m
        };
        RequestStopInput Confirm(RequestStopInput s,string? address=null,decimal? lat=null)=>new()
        {
            Id=s.Id,ClientKey=s.ClientKey,StopType=s.StopType,SequenceNumber=s.SequenceNumber,ContactName=s.ContactName,ContactPhone=s.ContactPhone,
            Address=address??s.Address,Latitude=lat??s.Latitude,Longitude=s.Longitude,WindowStartAt=s.WindowStartAt,WindowEndAt=s.WindowEndAt,Note=s.Note,
            LocationConfirmationToken=Receipts().Confirm(new(){ClientKey=s.ClientKey,Address=address??s.Address,Latitude=(lat??s.Latitude)!.Value,Longitude=s.Longitude!.Value}).Token
        };
        var start=DateTimeOffset.UtcNow.AddDays(30);start=new DateTimeOffset(start.Year,start.Month,start.Day,1,0,0,TimeSpan.Zero);
        first=new RequestStopInput{ClientKey=first.ClientKey,StopType="PICKUP",SequenceNumber=1,ContactName=first.ContactName,ContactPhone=first.ContactPhone,
            Address="Cổng 7, kho 12, địa chỉ tổng hợp dài",Latitude=first.Latitude,Longitude=first.Longitude,WindowStartAt=start,WindowEndAt=start.AddHours(2),Note="Gọi trước khi tới kho; không bỏ số cổng."};
        var input=new CreateTransportRequestDraftRequest
        {
            CustomerId=customer,RequestedPickupAt=start,RequestedDeliveryAt=start.AddHours(10),Stops=[Confirm(first),Confirm(second),Confirm(delivery)],
            CargoLots=[new(){CargoName="Gạo",Quantity=10,Unit="bao",WeightKg=250,VolumeM3=.5m,PickupStopKey=first.ClientKey,DeliveryStopKey=delivery.ClientKey,HandlingNote="Giữ khô"},
                new(){CargoName="Trái cây",Quantity=50,Unit="thùng",WeightKg=500,VolumeM3=2.5m,PickupStopKey=second.ClientKey,DeliveryStopKey=delivery.ClientKey,HandlingNote="Tránh đè"}]
        };
        TransportRequestDetailResponse created;
        await using(var db=Db())created=await Service(db).CreateDraftAsync(input);
        TransportRequestDetailResponse read;
        await using(var db=Db())read=await new TransportRequestReadService(db).GetByIdAsync(created.Request.Id);
        Assert.Equal(750m,read.Request.TotalWeightKg);Assert.Equal(3m,read.Request.TotalVolumeM3);Assert.Equal(2,read.Request.PickupCount);Assert.Equal(1,read.Request.DeliveryCount);
        Assert.Equal(start,read.RequestedPickupAt);Assert.Equal(first.Note,read.Stops[0].Note);Assert.Equal(first.WindowEndAt,read.Stops[0].WindowEndAt);
        var keys=read.Stops.ToDictionary(s=>s.Id,_=>Guid.NewGuid());
        var stops=read.Stops.Select(s=>new RequestStopInput{Id=s.Id,ClientKey=keys[s.Id],StopType=s.StopType=="Pickup"?"PICKUP":"DELIVERY",SequenceNumber=s.SequenceNumber,
            ContactName=s.ContactName,ContactPhone=s.ContactPhone,Address=s.Address,Latitude=s.Latitude,Longitude=s.Longitude,Note=s.Note,WindowStartAt=s.WindowStartAt,WindowEndAt=s.WindowEndAt}).ToList();
        stops[0]=Confirm(stops[0],"Địa chỉ mới theo lựa chọn tại ghim, cổng 8",10.765433m);
        var update=new UpdateTransportRequestDraftRequest{CustomerId=customer,RowVersion=read.Request.RowVersion,RequestedPickupAt=read.RequestedPickupAt,RequestedDeliveryAt=read.RequestedDeliveryAt,Stops=stops,
            CargoLots=read.CargoLots.Select(l=>new CargoLotInput{Id=l.Id,CargoName=l.CargoName,Quantity=l.Quantity,Unit=l.Unit,WeightKg=l.WeightKg,VolumeM3=l.VolumeM3,DeclaredValue=l.DeclaredValue,
                PickupStopKey=keys[l.PickupStopId],DeliveryStopKey=keys[l.DeliveryStopId],HandlingNote=l.HandlingNote}).ToList()};
        TransportRequestDetailResponse saved;
        await using(var db=Db())saved=await Service(db).UpdateDraftAsync(read.Request.Id,update);
        Assert.True(saved.Request.RowVersion>read.Request.RowVersion);Assert.Equal(read.Stops.Select(s=>s.Id),saved.Stops.Select(s=>s.Id));
        Assert.Equal(read.CargoLots.Select(l=>(l.Id,l.PickupStopId,l.DeliveryStopId,l.Quantity,l.WeightKg,l.VolumeM3,l.HandlingNote)),saved.CargoLots.Select(l=>(l.Id,l.PickupStopId,l.DeliveryStopId,l.Quantity,l.WeightKg,l.VolumeM3,l.HandlingNote)));
        Assert.Equal(10.765433m,saved.Stops[0].Latitude);Assert.Equal(stops[0].Address,saved.Stops[0].Address);Assert.All(saved.Stops,s=>Assert.NotNull(s.LocationConfirmedAt));
        await using(var stale=Db())await Assert.ThrowsAsync<ConflictException>(()=>Service(stale).UpdateDraftAsync(read.Request.Id,update));
        TransportRequestDetailResponse submitted;
        await using(var db=Db())submitted=await Service(db).SubmitAsync(saved.Request.Id,new(){RowVersion=saved.Request.RowVersion});
        Assert.Equal("PendingReview",submitted.Request.Status);Assert.True(submitted.Request.RowVersion>saved.Request.RowVersion);
        Assert.Equal(saved.Stops.Select(s=>(s.Id,s.Address,s.Latitude,s.Longitude,s.Note,s.WindowStartAt,s.WindowEndAt,s.LocationConfirmedAt)),submitted.Stops.Select(s=>(s.Id,s.Address,s.Latitude,s.Longitude,s.Note,s.WindowStartAt,s.WindowEndAt,s.LocationConfirmedAt)));
        await using(var db=Db())await Assert.ThrowsAsync<ConflictException>(()=>Service(db).UpdateDraftAsync(saved.Request.Id,update));
    }
}
