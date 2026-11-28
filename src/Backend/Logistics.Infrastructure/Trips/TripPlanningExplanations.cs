using System.Globalization;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;

namespace Logistics.Infrastructure.Trips;

internal sealed partial class TripPlanningService
{
    private static string Local(DateTimeOffset time) => time.ToOffset(TimeSpan.FromHours(7)).ToString("dd/MM/yyyy HH:mm",CultureInfo.InvariantCulture);
    private static EvaluationResource Resource(Trip trip) => new("Trip",trip.Id,trip.TripCode,trip.Status.ToString());
    private static string MissingActual(Trip trip,IReadOnlyList<TripStop> stops,IReadOnlyList<long> expected,IReadOnlyList<TripAssignment> assignments,DateTimeOffset now)
    {
        var facts=new List<string>();
        if(trip.ActualStartAt is null)facts.Add("thiếu giờ bắt đầu thực tế");
        if(trip.WorkCompletedAt is not null && trip.WorkEndLatitude is null) facts.Add("địa điểm kết thúc công việc chưa có tọa độ đã xác minh");
        if(trip.CompletedAt is null && trip.WorkCompletedAt is null)facts.Add("thiếu giờ hoàn tất thực tế");
        if(trip.CompletedAt > now)facts.Add("giờ hoàn tất nằm trong tương lai");
        if(trip.CompletedAt < trip.ActualStartAt)facts.Add("giờ hoàn tất sớm hơn bắt đầu thực tế");
        if(stops.Count==0 || !stops.Select(s=>s.RequestStopId).Order().SequenceEqual(expected.Order()))facts.Add("thiếu hoặc sai tập điểm so với yêu cầu");
        if(stops.Any(s=>s.CompletedAt is null))facts.Add("thiếu giờ kết thúc tại điểm");
        if(stops.Any(s=>s.Status is not (TripStopStatus.Completed or TripStopStatus.Partial or TripStopStatus.Failed)))facts.Add("còn điểm chưa kết thúc tác nghiệp");
        if(stops.Any(s=>s.CompletedAt < trip.ActualStartAt || s.CompletedAt > trip.CompletedAt))facts.Add("giờ tại điểm không nằm trong khoảng thực tế");
        var hasSequence=stops.Any(s=>s.ActualSequence is not null);
        if(hasSequence && (stops.Any(s=>s.ActualSequence is null or <=0) || stops.Select(s=>s.ActualSequence).Distinct().Count()!=stops.Count))facts.Add("thứ tự ghé thực tế thiếu hoặc trùng");
        var endpoints=stops.Where(s=>hasSequence ? s.ActualSequence==stops.Max(x=>x.ActualSequence) : s.CompletedAt==stops.Max(x=>x.CompletedAt)).ToArray();
        if(endpoints.Length!=1)facts.Add("chưa xác định duy nhất điểm kết thúc thực tế");
        else
        {
            var endpoint=endpoints[0];
            if(endpoint.ArrivedAt is null)facts.Add("thiếu giờ đến tại điểm kết thúc");
            if(endpoint.ArrivedAt < trip.ActualStartAt || endpoint.ArrivedAt > endpoint.CompletedAt || endpoint.CompletedAt!=stops.Max(s=>s.CompletedAt))facts.Add("thời gian/thứ tự điểm kết thúc không nhất quán");
            if(endpoint.Latitude is < -90 or >90 || endpoint.Longitude is < -180 or >180)facts.Add("tọa độ điểm kết thúc không hợp lệ");
        }
        if(!assignments.Any(a=>a.StartedAt is not null))facts.Add("thiếu giờ bắt đầu thực hiện của phân công");
        return facts.Count>0 ? string.Join("; ",facts) : "chưa xác minh duy nhất phân công của tài xế bao phủ thời điểm hoàn tất";
    }

    internal static void EvaluateCapacity(CargoLot[] lots, VehicleType? vehicle, List<DriverCondition> conditions,List<PlanningIssue> issues)
    {
        Check("WeightCapacity","Khối lượng","kg",lots.Where(l=>l.WeightKg<=0).ToArray(),lots.Sum(l=>l.WeightKg),vehicle?.MaximumWeightKg);
        Check("VolumeCapacity","Thể tích","m³",lots.Where(l=>l.VolumeM3 is null).ToArray(),lots.All(l=>l.VolumeM3 is not null) ? lots.Sum(l=>l.VolumeM3!.Value) : null,vehicle?.MaximumVolumeM3);
        void Check(string code,string name,string unit,CargoLot[] missing,decimal? actual,decimal? limit)
        {
            string outcome,message;
            if(lots.Length==0 || missing.Length>0 || limit is null)
            {
                outcome="InsufficientData";
                message=lots.Length==0 ? $"Chưa có lô hàng để kiểm {name.ToLowerInvariant()}."
                    : missing.Length>0 ? $"Thiếu {name.ToLowerInvariant()} hợp lệ ở lô {string.Join(", ",missing.Select(l=>l.CargoCode))}; chưa thể kết luận sức chở."
                    : $"Chưa có giới hạn {name.ToLowerInvariant()} của loại xe để đối chiếu.";
                if(missing.Length>0 || lots.Length==0) actual=null;
            }
            else
            {
                outcome=actual>limit ? "Failed" : "Passed";
                message=$"{name} {actual:0.###} {unit} / tối đa {limit:0.###} {unit}: "
                    +(outcome=="Passed" ? "đáp ứng." : $"vượt {actual-limit:0.###} {unit}.");
            }
            conditions.Add(new(code,outcome,message,"Kiểm tra khối lượng/thể tích từng lô tại yêu cầu vận chuyển và sức chở trong danh mục loại xe.",
                [new(name,actual,limit,unit)],missing.Select(l=>new EvaluationResource("CargoLot",l.Id,l.CargoCode)).ToArray()));
            if(outcome!="Passed")issues.Add(new(code,message));
        }
    }
}
