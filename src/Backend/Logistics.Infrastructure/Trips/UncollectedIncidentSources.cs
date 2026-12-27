using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Fulfillment = Logistics.Infrastructure.TransportRequests.RequestFulfillmentService;

namespace Logistics.Infrastructure.Trips;

public sealed partial class TripOperationsService
{
    private sealed record UncollectedBalanceRow(
        long LotId,
        decimal Quantity,
        decimal WeightKg,
        decimal ReservedQuantity,
        decimal ReservedWeightKg);

    // Same source/reservation API and draft writer as warehouse redelivery. A source
    // kind distinguishes original cargo IDs from handover item IDs; no synthetic stock.
    private async Task<IReadOnlyList<WarehouseSource>> UncollectedSourcesAsync(CancellationToken ct)
    {
        var lots = await db.CargoLots.AsNoTracking()
            .Include(c => c.PickupStop)
            .Include(c => c.DeliveryStop)
            .Include(c => c.Request)
            .ThenInclude(r => r.Customer)
            .Where(c => db.Trips.Any(t => t.RequestId == c.RequestId && t.Status == TripStatus.Failed))
            .OrderBy(c => c.Id)
            .ToListAsync(ct);
        if (lots.Count == 0)
        {
            return [];
        }

        var lotIds = lots.Select(l => l.Id).ToArray();
        var balances = await db.Database.SqlQuery<UncollectedBalanceRow>($"""
            SELECT u.lot_id AS "LotId",
                   b."Quantity",
                   b."WeightKg",
                   b."ReservedQuantity",
                   b."ReservedWeightKg"
            FROM unnest({lotIds}) AS u(lot_id)
            CROSS JOIN LATERAL public.log39_uncollected_balance(u.lot_id, NULL) AS b
            """).ToDictionaryAsync(x => x.LotId, ct);

        var activeLots = lots
            .Where(l => balances.TryGetValue(l.Id, out var b) && (b.Quantity > 0 || b.ReservedQuantity > 0))
            .ToArray();
        if (activeLots.Length == 0)
        {
            return [];
        }

        var activeLotIds = activeLots.Select(l => l.Id).ToArray();
        var activeRequestIds = activeLots.Select(l => l.RequestId).Distinct().ToArray();

        var tripsByRequestId = await db.Trips.AsNoTracking()
            .Where(t => activeRequestIds.Contains(t.RequestId))
            .Select(t => new { t.Id, t.RequestId, t.TripCode, t.RowVersion })
            .ToDictionaryAsync(t => t.RequestId, ct);

        var allChildren = await db.CargoLots.AsNoTracking()
            .Include(c => c.Request)
            .Where(c => c.OriginCargoLotId != null
                && activeLotIds.Contains(c.OriginCargoLotId.Value)
                && c.SupplementSource == SupplementSource.Uncollected)
            .ToListAsync(ct);
        var childrenByOrigin = allChildren.ToLookup(c => c.OriginCargoLotId!.Value);

        var childRequestIds = allChildren.Select(c => c.RequestId).Distinct().ToArray();
        var childTripsByRequestId = childRequestIds.Length == 0
            ? new Dictionary<long, Trip>()
            : await db.Trips.AsNoTracking()
                .Where(t => childRequestIds.Contains(t.RequestId))
                .ToDictionaryAsync(t => t.RequestId, ct);

        var progressByRequestId = await Fulfillment.LoadAsync(db, activeRequestIds, null, ct);
        var contractIds = progressByRequestId.Values
            .Where(p => p.CurrentContractId.HasValue)
            .Select(p => p.CurrentContractId!.Value)
            .Distinct()
            .ToArray();
        var contractCodesById = contractIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.Contracts.AsNoTracking()
                .Where(c => contractIds.Contains(c.Id))
                .Select(c => new { c.Id, c.ContractNumber })
                .ToDictionaryAsync(c => c.Id, c => c.ContractNumber, ct);

        var result = new List<WarehouseSource>(activeLots.Length);
        foreach (var lot in activeLots)
        {
            var trip = tripsByRequestId[lot.RequestId];
            var source = balances[lot.Id];
            var progress = progressByRequestId[lot.RequestId];
            var contractCode = progress.CurrentContractId is { } contractId
                ? contractCodesById.GetValueOrDefault(contractId)
                : null;
            var redeliveries = childrenByOrigin[lot.Id]
                .Select(c =>
                {
                    var childTrip = childTripsByRequestId.GetValueOrDefault(c.RequestId);
                    return new RedeliveryLink(
                        c.RequestId,
                        c.Request.RequestCode,
                        c.Request.Status.ToString(),
                        childTrip?.Id,
                        c.Quantity,
                        c.WeightKg,
                        childTrip?.TripCode,
                        childTrip?.Status.ToString());
                })
                .ToArray();

            result.Add(new(
                lot.Id,
                trip.RowVersion,
                trip.Id,
                trip.TripCode,
                lot.RequestId,
                lot.Request.RequestCode,
                lot.Request.Customer.CustomerName,
                lot.CargoCode,
                lot.CargoName,
                lot.Unit,
                source.Quantity + source.ReservedQuantity,
                source.WeightKg + source.ReservedWeightKg,
                source.ReservedQuantity,
                source.ReservedWeightKg,
                "Confirmed",
                lot.DeliveryStop.Address,
                redeliveries,
                progress.RootRequestId,
                progress.RootRequestCode,
                progress.CurrentContractId,
                contractCode)
            {
                SourceKind = "Uncollected",
                PickupAddress = lot.PickupStop.Address,
                PickupStopId = lot.PickupStopId,
                OriginalPickupContactName = lot.PickupStop.ContactName,
                OriginalPickupContactPhone = lot.PickupStop.ContactPhone
            });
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
