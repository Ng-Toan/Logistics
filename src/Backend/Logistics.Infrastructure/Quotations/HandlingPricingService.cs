using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Quotations;
using Logistics.Application.Staff;
using Logistics.Contracts.Quotations;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Staff;
using Microsoft.EntityFrameworkCore;
namespace Logistics.Infrastructure.Quotations;

public sealed class HandlingPricingService(LogisticsDbContext db, TimeProvider clock, IStaffWorkflowActor? actor = null)
{
    private sealed record Row(long Id, DateTimeOffset EffectiveFrom, string BandsJson);
    internal const long LockId=377650;
    public async Task<IReadOnlyList<HandlingTariffResponse>> ListAsync(CancellationToken ct)
    {
        var rows=await db.Database.SqlQuery<Row>($"""
            SELECT tariff_id AS "Id", effective_from AS "EffectiveFrom", bands::text AS "BandsJson"
            FROM public.handling_tariffs ORDER BY effective_from DESC
            """).ToArrayAsync(ct);
        var now=clock.GetUtcNow();
        return rows.Where(r=>r.EffectiveFrom>now).Concat(rows.Where(r=>r.EffectiveFrom<=now).Take(1)).Select(Map).ToArray();
    }
    internal async Task<HandlingTariffResponse?> ActiveAsync(CancellationToken ct, DateTimeOffset? evaluatedAt = null)
    {
        var now = evaluatedAt ?? clock.GetUtcNow();
        var rows = await db.Database.SqlQuery<Row>($"""
            SELECT tariff_id AS "Id", effective_from AS "EffectiveFrom", bands::text AS "BandsJson"
            FROM public.handling_tariffs WHERE effective_from<={now} ORDER BY effective_from DESC LIMIT 1
            """).ToArrayAsync(ct);
        return rows.Length == 0 ? null : Map(rows[0]);
    }
    internal async Task<HandlingPriceBasis> CalculateAsync(
        IReadOnlyList<HandlingPoint> points,
        IReadOnlyList<HandlingLot> lots,
        CancellationToken ct,
        DateTimeOffset? evaluatedAt = null)
    {
        var tariff = points.Any(p => p.Provider == "COMPANY") ? await ActiveAsync(ct, evaluatedAt) : null;
        return HandlingPriceCalculator.Calculate(points, lots, tariff);
    }
    public Task<HandlingTariffResponse> AddAsync(HandlingTariffInput input, long accountId, CancellationToken ct)
    {
        if(input.OperationId==Guid.Empty) throw new BadRequestException("Cần OperationId cho thao tác lưu bảng Bốc/dỡ.");
        return new QuotationCommandRunner(db,clock).RunAsync(accountId,"POST","/api/route-pricing/handling-tariffs",input.OperationId.ToString("N"),input,async _=>
        {
            var errors=HandlingPriceCalculator.ValidateBands(input.Bands); if(errors.Count>0)throw new ValidationException(errors);
            var now=clock.GetUtcNow();
            if(input.EffectiveFrom.ToOffset(TimeSpan.FromHours(7)).Date<now.ToOffset(TimeSpan.FromHours(7)).Date)throw new BadRequestException("Ngày hiệu lực phải từ hôm nay trở đi.");
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({LockId})",ct);
            var effective=input.EffectiveFrom<=now?now:input.EffectiveFrom.ToUniversalTime();
            var json=JsonSerializer.Serialize(input.Bands);
            var id=await db.Database.SqlQueryRaw<long>("SELECT nextval(pg_get_serial_sequence('public.handling_tariffs','tariff_id')) AS \"Value\"").SingleAsync(ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO public.handling_tariffs(tariff_id,effective_from,bands,created_by_account_id)
                OVERRIDING SYSTEM VALUE VALUES ({id},{effective},CAST({json} AS jsonb),{accountId})
                """,ct);
            StaffScope.Audit(db,actor,now,"HANDLING_TARIFF",id,"HANDLING_TARIFF_CREATED",new { effective, input.Bands },fallbackAccountId:accountId);
            await db.SaveChangesAsync(ct);
            return new HandlingTariffResponse(id,effective,input.Bands);
        },ct);
    }
    private static HandlingTariffResponse Map(Row r)=>new(r.Id,r.EffectiveFrom,JsonSerializer.Deserialize<HandlingTariffBand[]>(r.BandsJson)??[]);
}
