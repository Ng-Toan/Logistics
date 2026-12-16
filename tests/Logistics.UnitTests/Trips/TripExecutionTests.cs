using Logistics.Application.Common.Exceptions;
using Logistics.Application.Trips;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Trips;
using Microsoft.Extensions.Options;

namespace Logistics.UnitTests.Trips;

public sealed class TripExecutionFileTests
{
    private static ExecutionFileStore Store()=>new(Options.Create(new ExecutionStorageOptions()),new ContractEvidenceInspector());
    [Theory]
    [InlineData("../image.png","image/png",1)]
    [InlineData("image.png","image/png",0)]
    [InlineData("image.png","image/png",5000001)]
    [InlineData("image.pdf","application/pdf",1)]
    [InlineData("image.png","image/jpeg",1)]
    [InlineData("image.jpg","image/jpeg",10)]
    public async Task UnsafeNamesOversizeEmptyOrInvalidContentAreRejectedBeforeStorage(string name,string mime,int length)
        => await Assert.ThrowsAsync<BadRequestException>(()=>Store().ValidateAsync(name,mime,new byte[length],default));
    [Fact]
    public async Task ActualImageFormatMustMatchDeclaredMimeAndExtension()
    {
        using var bitmap=new SkiaSharp.SKBitmap(2,2);using var image=SkiaSharp.SKImage.FromBitmap(bitmap);using var png=image.Encode(SkiaSharp.SKEncodedImageFormat.Png,100);
        await Store().ValidateAsync("image.png","image/png",png.ToArray(),default);
        await Assert.ThrowsAsync<BadRequestException>(()=>Store().ValidateAsync("image.jpg","image/jpeg",png.ToArray(),default));
    }

    [Fact]
    public async Task PendingWriteCleanupUsesItsCapturedRootAndPreservesRetainedFiles()
    {
        var root=Path.Combine(Path.GetTempPath(),"log35-store-"+Guid.NewGuid().ToString("N"));
        var other=Path.Combine(root,"other");Directory.CreateDirectory(other);
        try
        {
            var options=new ExecutionStorageOptions{RootPath=root};
            var store=new ExecutionFileStore(Options.Create(options),new ContractEvidenceInspector());
            var committed=await store.PutAsync([1,2,3],default);
            string pendingKey;
            using(var pending=await store.PutPendingAsync([4,5,6],default))
            {
                pendingKey=pending.Key;
                Assert.Equal(36,pendingKey.Length);Assert.True(Guid.TryParseExact(pendingKey[..32],"N",out _));
                // Configuration changes cannot redirect deletion into another storage.
                File.WriteAllBytes(Path.Combine(other,pendingKey),[7,8,9]);options.RootPath=other;
            }
            Assert.False(File.Exists(Path.Combine(root,pendingKey)));
            Assert.Equal(new byte[]{1,2,3},await File.ReadAllBytesAsync(Path.Combine(root,committed)));
            Assert.Equal(new byte[]{7,8,9},await File.ReadAllBytesAsync(Path.Combine(other,pendingKey)));
        }
        finally
        {
            var resolved=Path.GetFullPath(root);
            if(!resolved.StartsWith(Path.GetFullPath(Path.GetTempPath()),StringComparison.OrdinalIgnoreCase)
                || !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(resolved),@"\Alog35-store-[a-f0-9]{32}\z"))throw new InvalidOperationException("Unsafe test cleanup.");
            Directory.Delete(resolved,true);
        }
    }

    [Fact]
    public async Task CancelledPendingWriteRemovesPartialFile()
    {
        var root=Path.Combine(Path.GetTempPath(),"log35-store-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var store=new ExecutionFileStore(Options.Create(new ExecutionStorageOptions{RootPath=root}),new ContractEvidenceInspector());
            using var cancelled=new CancellationTokenSource();cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>store.PutPendingAsync(new byte[5_000_000],cancelled.Token));
            Assert.Empty(Directory.GetFiles(root));
        }
        finally
        {
            var resolved=Path.GetFullPath(root);
            if(!resolved.StartsWith(Path.GetFullPath(Path.GetTempPath()),StringComparison.OrdinalIgnoreCase)
                || !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(resolved),@"\Alog35-store-[a-f0-9]{32}\z"))throw new InvalidOperationException("Unsafe test cleanup.");
            Directory.Delete(resolved,true);
        }
    }
}

public sealed class TripExecutionRulesTests
{
    [Theory]
    [InlineData(100,100,100,100,null,true)]
    [InlineData(70,70,100,100,"thiếu tại nguồn",true)]
    [InlineData(50,50,70,70,"khách nhận một phần",true)]
    [InlineData(70,70,70,70,null,true)]
    [InlineData(0,0,70,70,"không giao được",true)]
    [InlineData(0,0,70,70,null,false)]
    [InlineData(-1,0,100,100,"sai",false)]
    [InlineData(101,100,100,100,"sai",false)]
    [InlineData(71,70,70,70,"vượt nhận",false)]
    [InlineData(50,71,70,70,"vượt kg",false)]
    [InlineData(0,1,100,100,"mâu thuẫn",false)]
    [InlineData(1,0,100,100,"thiếu kg",false)]
    [InlineData(50,50,70,70,null,false)]
    public void ActualQuantityAndWeightRespectPlanReceiptAndReasons(int q,int kg,int available,int availableKg,string? reason,bool valid)
        => Assert.Equal(valid, ExecutionRules.ValidateActual(new(1,q,kg,reason),100,100,available,availableKg) is null);

    [Fact]
    public void DecimalPrecisionIsValidatedBeforeDatabaseRounding()
        => Assert.NotNull(ExecutionRules.ValidateActual(new(1,0.0001m,1,"test"),100,100,100,100));

    [Fact]
    public void CompanyCoordinateCannotBeAssumedFromAnAddress()
    {
        Assert.False(new CompanyHandoverOptions().Verified);
        Assert.False(new CompanyHandoverOptions { Latitude=0,Longitude=0,VerificationSource="test" }.Verified);
        Assert.False(new CompanyHandoverOptions { Latitude=10,Longitude=106 }.Verified);
        Assert.True(new CompanyHandoverOptions { Latitude=10,Longitude=106,VerificationSource="synthetic fixture" }.Verified);
    }
}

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
