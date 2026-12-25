using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Trips;
using Logistics.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Fulfillment = Logistics.Infrastructure.TransportRequests.RequestFulfillmentService;

namespace Logistics.Infrastructure.Trips;

public sealed partial class TripOperationsService
{
    public async Task<TripFailureCheck> FailureCheckAsync(long id,CancellationToken ct)
    {
        var trip=await db.Trips.AsNoTracking().SingleOrDefaultAsync(t=>t.Id==id,ct)
            ??throw new NotFoundException("Không tìm thấy chuyến.");
        // Administrative termination fields are SQL-owned, like completed_by_account_id;
        // the ordinary execution model must still read historical pre-upgrade fixtures.
        var json=await db.Database.SqlQuery<string>($"SELECT to_jsonb(t)::text AS \"Value\" FROM public.trips t WHERE trip_id={id}").SingleAsync(ct);
        using var data=JsonDocument.Parse(json);
        var root=data.RootElement;
        DateTimeOffset? ended=root.TryGetProperty("failed_at",out var at)&&at.ValueKind!=JsonValueKind.Null?at.GetDateTimeOffset():null;
        long? Id(string name)=>root.TryGetProperty(name,out var value)&&value.ValueKind!=JsonValueKind.Null?value.GetInt64():null;
        var incidents=await db.Incidents.AsNoTracking().Where(i=>i.TripId==id&&i.ContinuationStatus=="CANNOT_CONTINUE")
            .OrderByDescending(i=>i.ReportedAt).ThenByDescending(i=>i.Id)
            .Select(i=>new TripFailureIncident(i.Id,i.ReportedAt,i.Description,i.ContinuationStatus!)).ToListAsync(ct);
        var issues=new List<string>();
        if(trip.Status!=TripStatus.InProgress||trip.ActualStartAt==null||trip.WorkCompletedAt!=null||trip.CompletedAt!=null)
            issues.Add("Chỉ kết thúc thất bại chuyến đang thực hiện và chưa kết thúc công việc.");
        if(incidents.Count==0)issues.Add("Chuyến cần báo cáo Không thể tiếp tục của chính chuyến này.");
        if(trip.CurrentDriverId==null||!await db.TripAssignments.AnyAsync(a=>a.TripId==id&&a.DriverId==trip.CurrentDriverId
            &&a.IsCurrent&&a.StartedAt!=null&&a.EndedAt==null,ct))issues.Add("Phân công hiện hành không còn phù hợp; tải lại chuyến.");
        return new(id,trip.RowVersion,trip.Status.ToString(),ended,Id("failed_by_account_id"),Id("failure_incident_id"),incidents,issues);
    }

    public Task<TripFailureCheck> FailAsync(long id,FailTripCommand input,long actor,CancellationToken ct)
        =>Guard(()=>FailCoreAsync(id,input,actor,ct));

    private async Task<TripFailureCheck> FailCoreAsync(long id,FailTripCommand input,long actor,CancellationToken ct)
    {
        if(input.CommandId==Guid.Empty||input.RowVersion<0||input.IncidentId<=0)
            throw new BadRequestException("Cần mã thao tác, phiên bản chuyến và báo cáo làm căn cứ.");
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        db.ChangeTracker.Clear();
        await Fulfillment.LockTripAsync(db,id,ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM trips WHERE trip_id={id} FOR UPDATE",ct);
        await Admin(actor,ct);
        // Recheck identity while holding a shared account lock, matching execution/incident commands.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM accounts WHERE account_id={actor} FOR SHARE",ct);
        await Admin(actor,ct);
        var path=$"trip-fail/{id}";
        var replay=await Replay(actor,path,input.CommandId,input,ct);
        if(replay==null)
        {
            var check=await FailureCheckAsync(id,ct);
            if(!check.CanFail||check.RowVersion!=input.RowVersion||!check.Incidents.Any(i=>i.Id==input.IncidentId))
                throw new ConflictException("Chuyến hoặc căn cứ sự cố đã thay đổi. "+string.Join(" ",check.Issues)+" Tải lại trước khi xác nhận.");
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT d.driver_id FROM drivers d JOIN trip_assignments a USING(driver_id) WHERE a.trip_id={id} AND a.is_current FOR UPDATE OF d",ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM incidents WHERE incident_id={input.IncidentId} FOR SHARE",ct);
            // Capture current assignment recipient BEFORE UPDATE trips fires triggers or mutates assignment rows.
            var recipient = await db.TripAssignments
                .AsNoTracking()
                .Where(a => a.TripId == id && a.IsCurrent)
                .Select(a => new { a.Driver.AccountId, a.Trip.TripCode })
                .SingleOrDefaultAsync(ct);

            // SQL guard independently checks the incident, live Admin, transition and assignment.
            var now = clock.GetUtcNow();
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE trips SET status='FAILED',failed_at={now},failed_by_account_id={actor},failure_incident_id={input.IncidentId} WHERE trip_id={id}", ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE trip_assignments SET is_current=false,ended_at={now} WHERE trip_id={id} AND is_current", ct);
            SaveCommand(actor, path, input.CommandId, input, id, "TRIP_FAILED_AFTER_INCIDENT");

            if (recipient is not null)
            {
                var writer = notifications ?? new Logistics.Infrastructure.Notifications.NotificationWriter(db, clock);
                await writer.AddForAccountAsync(
                    recipient.AccountId,
                    NotificationType.Trip,
                    $"Chuyến đã đóng thất bại: {recipient.TripCode}",
                    $"Quản trị viên đã kết thúc thất bại chuyến {recipient.TripCode} do sự cố không thể tiếp tục.",
                    "TRIP",
                    id,
                    ct);
            }

            await db.SaveChangesAsync(ct);
            await Fulfillment.SyncTripAsync(db,id,actor,"Admin kết thúc chuyến do sự cố không thể tiếp tục",ct);
        }
        await tx.CommitAsync(ct);
        return await FailureCheckAsync(id,ct);
    }
}
