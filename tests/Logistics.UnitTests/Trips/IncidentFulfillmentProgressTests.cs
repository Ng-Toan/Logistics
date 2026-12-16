using Logistics.Contracts.TransportRequests;

namespace Logistics.UnitTests.Trips;

public sealed class IncidentFulfillmentProgressTests
{
    private static FulfillmentExecution Execution(long id,bool supplement,string status,bool ended=false)=>
        new(id,$"REQ-{id}","IN_PROGRESS",supplement,id,$"TRIP-{id}",status,"Partial",true,ended);
    private static RequestFulfillment Interrupted(params FulfillmentExecution[] executions)=>new()
    {RootRequestId=1,RootStatus="IN_PROGRESS",RootExpectedStatus="IN_PROGRESS",RootStarted=true,Executions=executions};

    [Theory][InlineData("IN_PROGRESS")][InlineData("PAUSED")]
    public void WholeChainPrefersGenuinelyActiveSupplementOverHistoricalFailures(string active)
    {
        var root=Interrupted(Execution(1,false,"FAILED",true),Execution(2,true,"FAILED"),Execution(3,true,active));
        Assert.Equal("RedeliveryInProgress",root.ExecutionProgressCode);
        Assert.False(root.CanAssessFinalCollection);
        Assert.Equal("IncidentInterrupted",(root with{Executions=root.Executions.Take(2).ToArray()}).ExecutionProgressCode);
    }
    [Theory][InlineData("None")][InlineData("Partial")]
    public void FailedSupplementBeforeOrAfterPickupIsInterruptedUntilObligationsComplete(string outcome)
    {
        var root=Interrupted(Execution(1,false,"FAILED",true),Execution(2,true,"FAILED") with{DeliveryOutcome=outcome});
        Assert.Equal("IncidentInterrupted",root.ExecutionProgressCode);
        var complete=root with{RootStatus="COMPLETED",RootExpectedStatus="COMPLETED",RootObligationsComplete=true,RootTripsCompleted=true,CurrentContractActive=true};
        Assert.Equal("Completed",complete.ExecutionProgressCode);Assert.True(complete.CanAssessFinalCollection);
        Assert.Equal("Completed",(complete with{RootStatus="CLOSED",RootExpectedStatus="CLOSED"}).ExecutionProgressCode);
    }
}
