using Logistics.Contracts.Trips;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Trips;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.IntegrationTests.Trips;

public sealed partial class SharedPlanningPostgreSqlTests
{
    private static async Task VerifyTripCodeSequence(DbContextOptions<LogisticsDbContext> options,NpgsqlConnection connection,long admin,
        Func<Task<(string Code,long Admin,long DriverAccount,long Request)>> seed)
    {
        await using var before=new LogisticsDbContext(options);
        var existing=await before.Trips.AsNoTracking().ToDictionaryAsync(t=>t.Id,t=>t.TripCode);
        // No production data or sequence is touched; this fixture owns its disposable database.
        await new NpgsqlCommand("SELECT setval('public.trip_code_seq',999998,true)",connection).ExecuteNonQueryAsync();
        var requests=new List<long>();
        for(int i=0;i<3;i++)requests.Add((await seed()).Request);
        var start=DateTimeOffset.Parse("2030-01-08T07:00:00+07:00");
        var created=await Task.WhenAll(requests.Select(async id=>
        {
            await using var context=new LogisticsDbContext(options);
            return await new TripManagementService(context,TimeProvider.System).CreateAsync(
                new CreateTripRequest(id,start,start.AddHours(2),true,"Synthetic test contact"),admin,default);
        }));
        Assert.Equal(new[]{"TRIP-1000000","TRIP-1000001","TRIP-999999"},created.Select(t=>t.Trip.TripCode).Order().ToArray());
        Assert.Equal(3,created.Select(t=>t.Trip.TripCode).Distinct().Count());
        foreach(var pair in existing)
            Assert.Equal(pair.Value,await before.Trips.AsNoTracking().Where(t=>t.Id==pair.Key).Select(t=>t.TripCode).SingleAsync());
        string skipped;
        await using(var tx=await connection.BeginTransactionAsync())
        {
            skipped=(string)(await new NpgsqlCommand("SELECT next_trip_code()",connection,tx).ExecuteScalarAsync())!;
            await tx.RollbackAsync();
        }
        var next=(string)(await new NpgsqlCommand("SELECT next_trip_code()",connection).ExecuteScalarAsync())!;
        Assert.Equal("TRIP-1000002",skipped);Assert.Equal("TRIP-1000003",next);
        var summary=await new TripManagementService(before,TimeProvider.System).ListAsync(default);
        Assert.Contains(summary,t=>t.CurrentDriverName is not null && t.ExecutionStartAt is not null && t.OccupiedUntil is not null);
    }
}
