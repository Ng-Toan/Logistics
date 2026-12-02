using Logistics.Contracts.Realtime;
namespace Logistics.Admin.Wpf.ViewModels;
// UI-independent reconciliation. GPS freshness and operational state remain independent.
public sealed class SimulationMonitorState(TimeProvider clock)
{
    private readonly Dictionary<long,SimulationDriver> rows=[];
    public IReadOnlyList<SimulationDriver> Drivers=>rows.Values.OrderBy(d=>d.DriverCode,StringComparer.Ordinal).ToArray();
    public long? SelectedId {get;set;}
    public string Filter {get;set;}="All";
    public string Search {get;set;}="";
    public bool IsStale(SimulationDriver d)=>d.Position is {} p&&clock.GetUtcNow()-p.RecordedAt>TimeSpan.FromSeconds(90);
    public void Snapshot(SimulationSnapshot snapshot)
    {
        var ids=snapshot.Drivers.Select(d=>d.DriverId).ToHashSet();
        foreach(var id in rows.Keys.Where(id=>!ids.Contains(id)).ToArray())rows.Remove(id);
        foreach(var row in snapshot.Drivers)
        {
            var next=row;
            if(rows.TryGetValue(row.DriverId,out var previous)&&previous.TripId==row.TripId&&previous.Context==row.Context
                && previous.Position is {} old && (row.Position is null||IsNewer(old,row.Position))) next=row with {Position=old};
            rows[row.DriverId]=next;
        }
        if(SelectedId is {} selected&&!rows.ContainsKey(selected))SelectedId=null;
    }
    private static bool IsNewer(SimulationPosition a,SimulationPosition b)=>a.RecordedAt>b.RecordedAt||(a.RecordedAt==b.RecordedAt&&a.LocationId>b.LocationId);
    public bool Location(DriverLocationUpdated e)
    {
        if(!e.IsSimulated||!rows.TryGetValue(e.DriverId,out var row)||row.TripId!=e.TripId||row.Context is not ("Execution" or "DepotReturn")
            ||(row.ContextStartedAt is {} start&&e.RecordedAt<start))return false;
        var position=new SimulationPosition(e.LocationId,e.TripId,e.DriverId,e.Latitude,e.Longitude,e.AccuracyMeters,e.RecordedAt,e.ReceivedAt??e.RecordedAt);
        if(row.Position is {} old&&!IsNewer(position,old))return false;
        rows[e.DriverId]=row with {Position=position};return true;
    }
    public IReadOnlyList<SimulationDriver> Visible=>Drivers.Where(d=>(Filter=="All"||Filter=="Stale"?Filter!="Stale"||IsStale(d):d.WorkState==Filter)
        &&(string.IsNullOrWhiteSpace(Search)||$"{d.Name} {d.DriverCode} {d.TripCode}".Contains(Search.Trim(),StringComparison.OrdinalIgnoreCase))).ToArray();
    public string Freshness(SimulationDriver d)=>d.Position is null?"Chưa có vị trí":IsStale(d)?"Vị trí cũ":"Vị trí mới (chu kỳ gửi tối đa 30 giây)";
    public SimulationDriver? Selected=>SelectedId is {} id?rows.GetValueOrDefault(id):null;
    public void Clear(){rows.Clear();SelectedId=null;}
}
