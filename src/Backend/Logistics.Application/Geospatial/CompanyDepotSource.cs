using Logistics.Application.Trips;
using Logistics.Contracts.Geospatial;

namespace Logistics.Application.Geospatial;

// A single read-only source; never promotes a geocode candidate or a Map Test visit.
public sealed class CompanyDepotSource(CompanyHandoverOptions options)
{
    public RouteOriginDto Read()
    {
        var value = options;
        // User confirmed Chùa Vạn Đức and the configured company handover are the same place.
        var verified = value.Verified;
        return new("CompanyDepot", "Kho công ty · Chùa Vạn Đức", value.Verified ? new()
        {
            Latitude = (double)value.Latitude!.Value, Longitude = (double)value.Longitude!.Value
        } : null, value.VerificationSource, verified);
    }
}
