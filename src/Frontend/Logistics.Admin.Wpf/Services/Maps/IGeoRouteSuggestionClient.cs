using Logistics.Contracts.Geospatial;
namespace Logistics.Admin.Wpf.Services.Maps;
public interface IGeoRouteSuggestionClient
{
    Task<RouteSuggestionResponse> SuggestAsync(RouteSuggestionRequest request, CancellationToken token);
    Task<RouteOriginDto?> ReadCompanyDepotAsync(CancellationToken token) => Task.FromResult<RouteOriginDto?>(null);
}
