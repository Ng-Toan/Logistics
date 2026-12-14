using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Trips;

public sealed partial class TripOperationsService
{
    // Same source/reservation API and draft writer as warehouse redelivery. A source
    // kind distinguishes original cargo IDs from handover item IDs; no synthetic stock.
    private async Task<IReadOnlyList<WarehouseSource>> UncollectedSourcesAsync(CancellationToken ct)
    {
        var lots=await db.CargoLots.AsNoTracking().Include(c=>c.PickupStop).Include(c=>c.DeliveryStop)
            .Include(c=>c.Request).ThenInclude(r=>r.Customer)
            .Where(c=>db.Trips.Any(t=>t.RequestId==c.RequestId&&t.Status==TripStatus.Failed)).ToListAsync(ct);
        var result=new List<WarehouseSource>();
        foreach(var lot in lots)
        {
            var trip=await db.Trips.AsNoTracking().SingleAsync(t=>t.RequestId==lot.RequestId,ct);
            var source=await db.Database.SqlQuery<UncollectedBalance>($"SELECT * FROM public.log39_uncollected_balance({lot.Id},NULL)").SingleAsync(ct);
            if(source.Quantity<=0&&source.ReservedQuantity<=0)continue;
            var children=await db.CargoLots.AsNoTracking().Include(c=>c.Request)
                .Where(c=>c.OriginCargoLotId==lot.Id&&c.SupplementSource==SupplementSource.Uncollected).ToListAsync(ct);
            var childIds=children.Select(c=>c.RequestId).ToArray();
            var trips=await db.Trips.AsNoTracking().Where(t=>childIds.Contains(t.RequestId)).ToListAsync(ct);
            var progress=await new Logistics.Infrastructure.TransportRequests.RequestFulfillmentService(db,clock).ReadAsync(lot.RequestId,ct);
            var contractCode=progress.CurrentContractId==null?null:await db.Contracts.Where(c=>c.Id==progress.CurrentContractId).Select(c=>c.ContractNumber).SingleOrDefaultAsync(ct);
            result.Add(new(lot.Id,trip.RowVersion,trip.Id,trip.TripCode,lot.RequestId,lot.Request.RequestCode,
                lot.Request.Customer.CustomerName,lot.CargoCode,lot.CargoName,lot.Unit,
                source.Quantity+source.ReservedQuantity,source.WeightKg+source.ReservedWeightKg,
                source.ReservedQuantity,source.ReservedWeightKg,"Confirmed",lot.DeliveryStop.Address,
                children.Select(c=>new RedeliveryLink(c.RequestId,c.Request.RequestCode,c.Request.Status.ToString(),trips.SingleOrDefault(t=>t.RequestId==c.RequestId)?.Id,c.Quantity,c.WeightKg,
                    trips.SingleOrDefault(t=>t.RequestId==c.RequestId)?.TripCode,trips.SingleOrDefault(t=>t.RequestId==c.RequestId)?.Status.ToString())).ToArray(),
                progress.RootRequestId,progress.RootRequestCode,progress.CurrentContractId,contractCode)
                {SourceKind="Uncollected",PickupAddress=lot.PickupStop.Address,PickupStopId=lot.PickupStopId,
                    OriginalPickupContactName=lot.PickupStop.ContactName,OriginalPickupContactPhone=lot.PickupStop.ContactPhone});
        }
        return result;
    }
    private sealed class UncollectedBalance
    {
        public decimal Quantity {get;set;}
        public decimal WeightKg {get;set;}
        public decimal ReservedQuantity {get;set;}
        public decimal ReservedWeightKg {get;set;}
    }
    private async Task ValidateUncollectedAsync(CargoLot lot,RedeliveryLine line,long parent,long? excluded,CancellationToken ct)
    {
        var trip=await db.Trips.AsNoTracking().SingleAsync(t=>t.RequestId==lot.RequestId,ct);
        if(lot.RequestId!=parent||trip.Status!=TripStatus.Failed||trip.RowVersion!=line.SourceVersion)
            throw new ConflictException("Nguồn chưa lấy hoặc phiên bản chuyến đã thay đổi.");
        var source=await db.Database.SqlQuery<UncollectedBalance>($"SELECT * FROM public.log39_uncollected_balance({lot.Id},{excluded})").SingleAsync(ct);
        if(!WarehouseRedeliveryRules.ValidBalance(source.Quantity-line.Quantity,source.WeightKg-line.WeightKg))
            throw new ConflictException(WarehouseRedeliveryRules.BalanceMessage);
    }
}
