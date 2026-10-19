using Logistics.Contracts.TransportRequests;
namespace Logistics.Application.TransportRequests;

public interface IRequestLocationConfirmationService
{
    RequestLocationConfirmationResponse Confirm(ConfirmRequestLocationRequest request);
    DateTimeOffset Validate(RequestStopInput stop);
}
