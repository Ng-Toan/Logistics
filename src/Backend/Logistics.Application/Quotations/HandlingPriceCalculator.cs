using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Quotations;
namespace Logistics.Application.Quotations;

public sealed record HandlingPoint(long Id, int Order, string Type, string Address, string? Provider);
public sealed record HandlingLot(long Id, long PickupStopId, long DeliveryStopId, decimal? WeightKg);
public static class HandlingPriceCalculator
{
    public static IReadOnlyDictionary<string, string[]> ValidateBands(IReadOnlyList<HandlingTariffBand>? bands)
    {
        if (bands is null || bands.Count is < 1 or > 100 || bands.Any(b => b is null || b.ThroughKg <= 0 || b.ThroughKg > 99999999999.999m
            || decimal.Round(b.ThroughKg, 3) != b.ThroughKg || b.PriceVnd <= 0 || !QuotationMoney.IsWholeVnd(b.PriceVnd))
            || bands.Zip(bands.Skip(1)).Any(p => p.First.ThroughKg >= p.Second.ThroughKg || p.First.PriceVnd > p.Second.PriceVnd))
            return new Dictionary<string, string[]> { ["Bands"] = ["Dải kg phải tăng liên tục từ 0 theo cận trên, tối đa 3 số lẻ; giá nguyên VND, dương và không giảm."] };
        return new Dictionary<string, string[]>();
    }
    public static HandlingPriceBasis Calculate(IReadOnlyList<HandlingPoint> points, IReadOnlyList<HandlingLot> lots, HandlingTariffResponse? tariff)
    {
        if (tariff is not null && ValidateBands(tariff.Bands).Count > 0) throw new ValidationException(ValidateBands(tariff.Bands));
        var errors = new Dictionary<string, string[]>();
        if(points.Count==0) errors["Stops"]=["Chưa có điểm để tính phí Bốc/dỡ."];
        var ids=points.Select(p=>p.Id).ToHashSet();
        for(var i=0;i<lots.Count;i++)
        {
            if(!ids.Contains(lots[i].PickupStopId))errors[$"CargoLots[{i}].PickupStopKey"]=["Chưa liên kết đúng điểm lấy."];
            if(!ids.Contains(lots[i].DeliveryStopId))errors[$"CargoLots[{i}].DeliveryStopKey"]=["Chưa liên kết đúng điểm giao."];
        }
        var result = new List<HandlingPointBasis>();
        for(var i=0; i<points.Count; i++)
        {
            var p=points[i]; var key=$"Stops[{i}].HandlingProvider";
            if(p.Type is not ("Pickup" or "PICKUP" or "Delivery" or "DELIVERY")) { errors[$"Stops[{i}].StopType"]=["Chọn đúng loại điểm lấy hoặc giao."]; continue; }
            if(HandlingProviderValidation.Error(p.Provider,true) is {} error) { errors[key]=[error]; continue; }
            var linked=lots.Where(l => p.Type is "Pickup" or "PICKUP" ? l.PickupStopId==p.Id : l.DeliveryStopId==p.Id).ToArray();
            if(linked.Length==0 || linked.Any(l=>l.WeightKg is null or <=0)) { errors[$"Stops[{i}].WeightKg"]=["Điểm chưa có đủ khối lượng dương của các lô liên kết."]; continue; }
            var kg=linked.Sum(l=>l.WeightKg!.Value);
            if(p.Provider=="CUSTOMER") { result.Add(new(p.Id,p.Order,p.Type,p.Address,p.Provider!,kg,null,null,0)); continue; }
            var band=tariff?.Bands.FirstOrDefault(b=>kg<=b.ThroughKg);
            if(band is null) { errors[$"Stops[{i}].WeightKg"]=["Chưa có bảng Bốc/dỡ đang hiệu lực hoặc kg tại điểm vượt phạm vi bảng giá."]; continue; }
            var index=tariff!.Bands.ToList().IndexOf(band);
            result.Add(new(p.Id,p.Order,p.Type,p.Address,p.Provider!,kg,index==0?0:tariff.Bands[index-1].ThroughKg,band.ThroughKg,band.PriceVnd));
        }
        if(errors.Count>0) throw new ValidationException(errors);
        return new(points.Any(p=>p.Provider=="COMPANY")?tariff?.Id:null,points.Any(p=>p.Provider=="COMPANY")?tariff?.EffectiveFrom:null,result);
    }
}
