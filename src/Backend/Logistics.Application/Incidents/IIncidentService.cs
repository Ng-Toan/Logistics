using Logistics.Contracts.Incidents;

namespace Logistics.Application.Incidents;

public interface IIncidentService
{
    Task<IReadOnlyList<IncidentResponse>> ListAsync(long actorId, CancellationToken cancellationToken);
    Task<IncidentResponse> GetAsync(long actorId, long incidentId, CancellationToken cancellationToken);
    Task<IncidentResponse> CreateAsync(long actorId, IncidentCreateRequest request, CancellationToken cancellationToken);
    Task<IncidentResponse> AddUpdateAsync(long actorId, long incidentId, IncidentUpdateRequest request, CancellationToken cancellationToken);
    Task<IncidentResponse> AcceptAsync(long actorId, long incidentId, IncidentTransitionRequest request, CancellationToken cancellationToken);
    Task<IncidentResponse> ResolveAsync(long actorId, long incidentId, IncidentTransitionRequest request, CancellationToken cancellationToken);
    Task<IncidentAttachmentResponse> UploadAsync(long actorId, long incidentId, string name, string contentType, byte[] bytes, CancellationToken cancellationToken);
    Task<(byte[] Bytes, IncidentAttachmentResponse File)> DownloadAsync(long actorId, long incidentId, long fileId, CancellationToken cancellationToken);
}
