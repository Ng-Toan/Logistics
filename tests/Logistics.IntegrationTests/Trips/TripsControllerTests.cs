using System.Security.Claims;
using Logistics.Api.Controllers;
using Logistics.Application.Trips;
using Logistics.Contracts.Trips;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.IntegrationTests.Trips;

public sealed class TripsControllerTests
{
    [Fact]
    public async Task CreateUsesAuthenticatedAdminAndReturnsDetailLocation()
    {
        var service = new RecordingService();
        var controller = new TripsController(service)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, "17")], "test"))
                }
            }
        };
        var start = DateTimeOffset.UtcNow.AddDays(1);
        var input = new CreateTripRequest(42, start, start.AddHours(2));

        var result = await controller.Create(input, CancellationToken.None);

        Assert.Equal(17, service.ActorId);
        Assert.Equal(input, service.Input);
        var created = Assert.IsType<CreatedAtActionResult>(result.Result);
        Assert.Equal(nameof(TripsController.Get), created.ActionName);
        Assert.Equal(7L, created.RouteValues!["id"]);
    }

    private sealed class RecordingService : ITripManagementService
    {
        public long ActorId { get; private set; }
        public CreateTripRequest? Input { get; private set; }
        public Task<TripDetailResponse> CreateAsync(CreateTripRequest input, long actorId, CancellationToken token)
        {
            ActorId = actorId;
            Input = input;
            return Task.FromResult(new TripDetailResponse(
                new TripSummaryResponse(7, "TRP-7", input.RequestId, "REQ-42", "Test",
                    "WaitingAssignment", input.PlannedStartAt, input.PlannedEndAt, 0, 1, 1),
                null, null, null, null, null, [], []));
        }
        public Task<IReadOnlyList<EligibleTripRequestResponse>> EligibleRequestsAsync(CancellationToken token)
            => throw new NotImplementedException();
        public Task<TripCreatePreviewResponse> PreviewAsync(long requestId, CancellationToken token)
            => throw new NotImplementedException();
        public Task<IReadOnlyList<TripSummaryResponse>> ListAsync(CancellationToken token)
            => throw new NotImplementedException();
        public Task<TripDetailResponse> GetAsync(long id, CancellationToken token)
            => throw new NotImplementedException();
        public Task<TripDetailResponse> UpdateTimeAsync(long id, UpdateTripTimeRequest input,
            long actorId, CancellationToken token) => throw new NotImplementedException();
    }
}
