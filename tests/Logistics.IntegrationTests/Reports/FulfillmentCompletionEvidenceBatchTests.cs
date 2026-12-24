using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.TransportRequests;
using Logistics.IntegrationTests.Support;

namespace Logistics.IntegrationTests.Reports;

public sealed class FulfillmentCompletionEvidenceBatchTests
{
    [Fact]
    public async Task ReadManyAsync_MatchesReadAsyncAcrossSharedTripsPartialStopsHandoversAndFutureTimes()
    {
        var now = new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);

        await using var db = InMemoryDbFactory.Create();

        var trip1 = new Trip
        {
            Id = 1,
            TripCode = "TRP-001",
            RequestId = 101,
            Status = TripStatus.Completed,
            PlannedStartAt = now.AddHours(-10),
            PlannedEndAt = now.AddHours(-6),
            WorkCompletedAt = now.AddHours(-5),
            CompletedAt = now.AddHours(-4)
        };
        var trip2 = new Trip
        {
            Id = 2,
            TripCode = "TRP-002",
            RequestId = 102,
            Status = TripStatus.Completed,
            PlannedStartAt = now.AddHours(-8),
            PlannedEndAt = now.AddHours(-4),
            WorkCompletedAt = now.AddHours(-3),
            CompletedAt = now.AddHours(-2)
        };
        var tripFuture = new Trip
        {
            Id = 3,
            TripCode = "TRP-003",
            RequestId = 103,
            Status = TripStatus.Completed,
            PlannedStartAt = now.AddHours(-5),
            PlannedEndAt = now.AddHours(-1),
            WorkCompletedAt = now.AddHours(2),
            CompletedAt = now.AddHours(2)
        };
        db.Trips.AddRange(trip1, trip2, tripFuture);

        db.ReturnHandovers.Add(new ReturnHandover
        {
            Id = 1,
            TripId = 1,
            DriverId = 1,
            Status = ReturnHandoverStatus.Confirmed,
            HandedOverAt = now.AddHours(-2),
            ConfirmedAt = now.AddHours(-1),
            Note = "Delayed confirmation"
        });

        db.TripStops.AddRange(
            new TripStop
            {
                Id = 1,
                TripId = 1,
                RequestStopId = 1,
                PlannedSequence = 1,
                StopType = StopType.Delivery,
                Address = "A",
                Status = TripStopStatus.Completed,
                SkippedNoCargo = false,
                CompletedAt = now.AddHours(-6)
            },
            new TripStop
            {
                Id = 2,
                TripId = 1,
                RequestStopId = 2,
                PlannedSequence = 2,
                StopType = StopType.Delivery,
                Address = "B",
                Status = TripStopStatus.Completed,
                SkippedNoCargo = true,
                CompletedAt = now.AddHours(-5)
            },
            new TripStop
            {
                Id = 3,
                TripId = 2,
                RequestStopId = 3,
                PlannedSequence = 1,
                StopType = StopType.Delivery,
                Address = "C",
                Status = TripStopStatus.Partial,
                SkippedNoCargo = false,
                CompletedAt = now.AddHours(-4)
            },
            new TripStop
            {
                Id = 4,
                TripId = 2,
                RequestStopId = 4,
                PlannedSequence = 2,
                StopType = StopType.Delivery,
                Address = "D",
                Status = TripStopStatus.Completed,
                SkippedNoCargo = false,
                CompletedAt = null
            });

        await db.SaveChangesAsync();

        var progresses = new[]
        {
            // Root 101: completed with delayed handover confirmation & skipped stop
            CompletedProgress(101, [Exec(101, 1, "COMPLETED")]),
            // Root 102: shares trip 1 with root 101 AND uses trip 2 with missing stop completion time
            CompletedProgress(102, [Exec(102, 1, "COMPLETED"), Exec(102, 2, "COMPLETED")]),
            // Root 103: future work completion timestamp -> MissingOperationalCompletionTime
            CompletedProgress(103, [Exec(103, 3, "COMPLETED")]),
            // Root 104: not completed / needs reconciliation
            new RequestFulfillment
            {
                RequestId = 104,
                RootRequestId = 104,
                RequestStatus = "IN_PROGRESS",
                RootStatus = "IN_PROGRESS",
                RootStarted = true,
                RootObligationsComplete = false,
                RootTripsCompleted = false,
                Executions = [Exec(104, 1, "COMPLETED")]
            },
            // Root 105: missing trip row
            CompletedProgress(105, [Exec(105, 999, "COMPLETED")]),
            // Root 106: completed flag set but execution not operationally completed
            CompletedProgress(106, [Exec(106, 1, "IN_PROGRESS", operationallyCompleted: false)])
        };

        var batched = await FulfillmentCompletionEvidence.ReadManyAsync(db, progresses, now, CancellationToken.None);
        Assert.Equal(progresses.Length, batched.Count);

        foreach (var progress in progresses)
        {
            var single = await FulfillmentCompletionEvidence.ReadAsync(db, progress, now, CancellationToken.None);
            Assert.Equal(single, batched[progress.RequestId]);
        }

        // Verify specific expected semantics explicitly
        Assert.Equal(now.AddHours(-6), batched[101].CustomerFinishedAt);
        Assert.Equal(now.AddHours(-1), batched[101].OperationsFinishedAt);
        Assert.Null(batched[101].Issue);

        Assert.Null(batched[102].CustomerFinishedAt);
        Assert.Equal("MissingDeliveryCompletionTime", batched[102].Issue);
        Assert.Equal(now.AddHours(-1), batched[102].OperationsFinishedAt);

        Assert.Null(batched[103].OperationsFinishedAt);
        Assert.Equal("MissingOperationalCompletionTime", batched[103].Issue);

        Assert.Equal("MissingTripEvidence", batched[105].Issue);
        Assert.Equal("PendingOperationalCompletion", batched[106].Issue);
    }

    private static RequestFulfillment CompletedProgress(long requestId, FulfillmentExecution[] executions) =>
        new()
        {
            RequestId = requestId,
            RootRequestId = requestId,
            RequestStatus = "COMPLETED",
            RootStatus = "COMPLETED",
            RootStarted = true,
            RootObligationsComplete = true,
            RootTripsCompleted = true,
            Executions = executions
        };

    private static FulfillmentExecution Exec(
        long requestId,
        long tripId,
        string tripStatus,
        bool operationallyCompleted = true) =>
        new(requestId, $"REQ-{requestId}", "COMPLETED", false, tripId, $"TRP-{tripId}", tripStatus, "DELIVERED", true, operationallyCompleted);
}
