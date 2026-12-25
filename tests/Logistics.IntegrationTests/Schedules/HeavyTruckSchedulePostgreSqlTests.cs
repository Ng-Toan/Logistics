using System.Data;
using System.Data.Common;
using System.Text.Json;
using Logistics.Application.Abstractions.AuditLogs;
using Logistics.Application.Abstractions.Drivers;
using Logistics.Application.Abstractions.Schedules;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.AuditLogs;
using Logistics.Contracts.Drivers;
using Logistics.Contracts.Schedules;
using Logistics.Domain.Enums;
using Logistics.Infrastructure;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Logistics.IntegrationTests.Schedules;

public sealed class HeavyTruckSchedulePostgreSqlTests
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);
    private static readonly DateTimeOffset BaseNowUtc =
        new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero); // Before Monday 2099-01-05
    private static readonly DateOnly Week1Monday = new(2099, 1, 5);
    private static readonly DateOnly Week2Monday = new(2099, 1, 12);
    private static readonly DateOnly Week3Monday = new(2099, 1, 19);

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    private sealed class SignalOnSqlInterceptor(
        Func<string, bool> matches,
        bool pauseAfterRead = false) : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _reached =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _fired;

        public Task Reached => _reached.Task;

        public void Release() => _release.TrySetResult();

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (pauseAfterRead && matches(command.CommandText) && Interlocked.CompareExchange(ref _fired, 1, 0) == 0)
            {
                _reached.TrySetResult();
                await _release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }

            return await base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }

        public override async ValueTask<object?> ScalarExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            object? result,
            CancellationToken cancellationToken = default)
        {
            if (matches(command.CommandText) && Interlocked.CompareExchange(ref _fired, 1, 0) == 0)
            {
                _reached.TrySetResult();
                await _release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }

            return await base.ScalarExecutedAsync(command, eventData, result, cancellationToken);
        }

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            if (matches(command.CommandText) && Interlocked.CompareExchange(ref _fired, 1, 0) == 0)
            {
                _reached.TrySetResult();
                await _release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }

            return await base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed record SeedData(
        long AdminAccountId,
        long LightVanId,
        long EdgeLightId,
        long EdgeHeavyId,
        long LargeHeavyId,
        long CodeFallbackId,
        long DriverLightId,
        long DriverEdgeLightId,
        long DriverEdgeHeavyId,
        long DriverLargeHeavyId,
        long DriverFallbackId,
        long DriverNullVehicleId,
        long DriverPeerId);

    [DbUpFact]
    public async Task BoundaryVehicleWeightsAndCodeFallbackEnforcedInScheduleWrite()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        var seed = await BootstrapAndSeedAsync(owned);
        var clock = new MutableClock(BaseNowUtc);

        await using var provider = BuildProvider(owned.ConnectionString, clock);
        using var scope = provider.CreateScope();
        var writer = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();

        // Valid light edge (2499.999 kg) morning, null vehicle morning, heavy edge (2500 kg) night,
        // heavy edge leave & day-off, fallback code night, large heavy night.
        var created = await writer.CreateAsync(new CreateWorkScheduleRequest(
            Week1Monday,
            [
                Shift(seed.DriverEdgeLightId, Week1Monday, "MORNING"),
                Shift(seed.DriverLightId, Week1Monday.AddDays(1), "AFTERNOON"),
                Shift(seed.DriverNullVehicleId, Week1Monday, "MORNING"),
                Shift(seed.DriverEdgeHeavyId, Week1Monday, "NIGHT"),
                Shift(seed.DriverLargeHeavyId, Week1Monday, "NIGHT"),
                Shift(seed.DriverFallbackId, Week1Monday, "NIGHT"),
                Leave(seed.DriverEdgeHeavyId, Week1Monday.AddDays(2)),
                DayOff(seed.DriverEdgeHeavyId, Week1Monday.AddDays(3))
            ]),
            seed.AdminAccountId);

        Assert.NotNull(created.Schedule);
        var heavyEntry = Assert.Single(created.Entries, e => e.DriverId == seed.DriverEdgeHeavyId && e.EntryType == "SHIFT");
        Assert.Equal("NIGHT", heavyEntry.ShiftType);
        Assert.Equal("HEAVY_2500", heavyEntry.VehicleTypeCode);
        Assert.Equal(2500m, heavyEntry.VehicleTypeMaxWeightKg);

        // Verify heavy-edge driver also sees vehicle metadata in GetMyPublishedWeekAsync after publishing.
        var published = await writer.PublishAsync(
            created.Schedule!.Id,
            new PublishWorkScheduleRequest(created.Schedule.RowVersion),
            seed.AdminAccountId);
        Assert.Equal("PUBLISHED", published.Schedule!.Status);

        var heavyAccountId = await ScalarLongAsync(
            owned.ConnectionString,
            "SELECT account_id FROM public.drivers WHERE driver_id = @id",
            ("id", seed.DriverEdgeHeavyId));
        var reader = scope.ServiceProvider.GetRequiredService<IWorkScheduleReadService>();
        var driverWeek = await reader.GetMyPublishedWeekAsync(heavyAccountId, Week1Monday);
        Assert.All(driverWeek.Entries, entry =>
        {
            Assert.Equal("HEAVY_2500", entry.VehicleTypeCode);
            Assert.Equal(2500m, entry.VehicleTypeMaxWeightKg);
        });

        // Reject morning & afternoon for 2500 kg, 3500 kg, and case-insensitive truck_2_5t fallback.
        var draft2 = await writer.CreateAsync(new CreateWorkScheduleRequest(
            Week2Monday,
            [Shift(seed.DriverLightId, Week2Monday, "MORNING")]),
            seed.AdminAccountId);

        await Assert.ThrowsAsync<BusinessRuleException>(() => writer.AddEntryAsync(
            draft2.Schedule!.Id,
            new AddWorkScheduleEntryRequest(Shift(seed.DriverEdgeHeavyId, Week2Monday, "MORNING")),
            seed.AdminAccountId));
        await Assert.ThrowsAsync<BusinessRuleException>(() => writer.AddEntryAsync(
            draft2.Schedule!.Id,
            new AddWorkScheduleEntryRequest(Shift(seed.DriverEdgeHeavyId, Week2Monday, "AFTERNOON")),
            seed.AdminAccountId));
        await Assert.ThrowsAsync<BusinessRuleException>(() => writer.AddEntryAsync(
            draft2.Schedule!.Id,
            new AddWorkScheduleEntryRequest(Shift(seed.DriverLargeHeavyId, Week2Monday, "MORNING")),
            seed.AdminAccountId));
        await Assert.ThrowsAsync<BusinessRuleException>(() => writer.AddEntryAsync(
            draft2.Schedule!.Id,
            new AddWorkScheduleEntryRequest(Shift(seed.DriverFallbackId, Week2Monday, "MORNING")),
            seed.AdminAccountId));

        // Existing Sunday and Saturday-night restrictions remain enforced.
        await Assert.ThrowsAsync<BusinessRuleException>(() => writer.AddEntryAsync(
            draft2.Schedule!.Id,
            new AddWorkScheduleEntryRequest(Shift(seed.DriverLightId, Week2Monday.AddDays(6), "MORNING")),
            seed.AdminAccountId));
        await Assert.ThrowsAsync<BusinessRuleException>(() => writer.AddEntryAsync(
            draft2.Schedule!.Id,
            new AddWorkScheduleEntryRequest(Shift(seed.DriverEdgeHeavyId, Week2Monday.AddDays(5), "NIGHT")),
            seed.AdminAccountId));
    }

    [DbUpFact]
    public async Task AtomicRollbackLeavesNoPartialRowsNotificationsOrAuditOnRejection()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        var seed = await BootstrapAndSeedAsync(owned);
        var clock = new MutableClock(BaseNowUtc);

        await using var provider = BuildProvider(owned.ConnectionString, clock);
        using (var scope = provider.CreateScope())
        {
            var writer = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
            await Assert.ThrowsAsync<BusinessRuleException>(() => writer.CreateAsync(
                new CreateWorkScheduleRequest(
                    Week1Monday,
                    [
                        Shift(seed.DriverLightId, Week1Monday, "MORNING"),
                        Shift(seed.DriverEdgeHeavyId, Week1Monday, "MORNING")
                    ]),
                seed.AdminAccountId));
        }

        Assert.Equal(0, await ScalarLongAsync(owned.ConnectionString, "SELECT COUNT(*) FROM public.work_schedules"));
        Assert.Equal(0, await ScalarLongAsync(owned.ConnectionString, "SELECT COUNT(*) FROM public.work_schedule_entries"));
        Assert.Equal(0, await ScalarLongAsync(owned.ConnectionString, "SELECT COUNT(*) FROM public.audit_logs"));
        Assert.Equal(0, await ScalarLongAsync(owned.ConnectionString, "SELECT COUNT(*) FROM public.notifications"));

        // Seed a legacy invalid Draft entry directly (simulating a pre-rule row) and confirm Publish rejects atomically.
        long scheduleId;
        long rowVersion;
        using (var scope = provider.CreateScope())
        {
            var writer = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
            var created = await writer.CreateAsync(
                new CreateWorkScheduleRequest(Week1Monday, [Shift(seed.DriverLightId, Week1Monday, "MORNING")]),
                seed.AdminAccountId);
            scheduleId = created.Schedule!.Id;
            rowVersion = created.Schedule.RowVersion;
        }

        var auditBeforePublish = await ScalarLongAsync(owned.ConnectionString, "SELECT COUNT(*) FROM public.audit_logs");
        await ExecSqlAsync(
            owned.ConnectionString,
            "UPDATE public.drivers SET vehicle_type_id = @vt WHERE driver_id = @d",
            ("vt", seed.EdgeHeavyId),
            ("d", seed.DriverLightId));

        using (var scope = provider.CreateScope())
        {
            var writer = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
            await Assert.ThrowsAsync<BusinessRuleException>(() => writer.PublishAsync(
                scheduleId,
                new PublishWorkScheduleRequest(rowVersion),
                seed.AdminAccountId));
        }

        Assert.Equal("DRAFT", await ScalarStringAsync(
            owned.ConnectionString,
            "SELECT status FROM public.work_schedules WHERE work_schedule_id = @id",
            ("id", scheduleId)));
        Assert.Equal(auditBeforePublish, await ScalarLongAsync(owned.ConnectionString, "SELECT COUNT(*) FROM public.audit_logs"));
        Assert.Equal(0, await ScalarLongAsync(owned.ConnectionString, "SELECT COUNT(*) FROM public.notifications"));
    }

    [DbUpFact]
    public async Task CreateVsVehicleChangeSerializesInBothLockOrders()
    {
        // Order 1: Create locks driver first -> Update waits then gets ConflictException.
        using (var owned = new DatabaseMigrationTests.OwnedDatabase())
        {
            var seed = await BootstrapAndSeedAsync(owned);
            var clock = new MutableClock(BaseNowUtc);
            var createBarrier = new SignalOnSqlInterceptor(
                sql => sql.Contains("vehicle_types", StringComparison.OrdinalIgnoreCase),
                pauseAfterRead: true);

            await using var p1 = BuildProvider(owned.ConnectionString, clock, createBarrier);
            await using var p2 = BuildProvider(owned.ConnectionString, clock);

            var createTask = Task.Run(async () =>
            {
                using var scope = p1.CreateScope();
                var writer = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
                return await writer.CreateAsync(
                    new CreateWorkScheduleRequest(Week1Monday, [Shift(seed.DriverLightId, Week1Monday, "MORNING")]),
                    seed.AdminAccountId);
            });

            await createBarrier.Reached.WaitAsync(TimeSpan.FromSeconds(10));

            var updateTask = Task.Run(async () =>
            {
                using var scope = p2.CreateScope();
                var drivers = scope.ServiceProvider.GetRequiredService<IDriverManagementService>();
                return await drivers.UpdateDriverAsync(
                    seed.DriverLightId,
                    BuildUpdateRequest(seed.DriverLightId, seed.EdgeHeavyId, "0901000001"),
                    seed.AdminAccountId);
            });

            await WaitForLockWaitAsync(owned.ConnectionString);
            createBarrier.Release();

            var created = await createTask;
            Assert.NotNull(created.Schedule);
            await Assert.ThrowsAsync<ConflictException>(() => updateTask);
        }

        // Order 2: Update locks driver first -> Create waits then gets BusinessRuleException and rolls back.
        using (var owned = new DatabaseMigrationTests.OwnedDatabase())
        {
            var seed = await BootstrapAndSeedAsync(owned);
            var clock = new MutableClock(BaseNowUtc);
            var updateBarrier = new SignalOnSqlInterceptor(
                sql => sql.Contains("FROM accounts WHERE account_id", StringComparison.OrdinalIgnoreCase)
                    && sql.Contains("FOR UPDATE", StringComparison.OrdinalIgnoreCase),
                pauseAfterRead: true);

            await using var p1 = BuildProvider(owned.ConnectionString, clock, updateBarrier);
            await using var p2 = BuildProvider(owned.ConnectionString, clock);

            var updateTask = Task.Run(async () =>
            {
                using var scope = p1.CreateScope();
                var drivers = scope.ServiceProvider.GetRequiredService<IDriverManagementService>();
                return await drivers.UpdateDriverAsync(
                    seed.DriverLightId,
                    BuildUpdateRequest(seed.DriverLightId, seed.EdgeHeavyId, "0901000001"),
                    seed.AdminAccountId);
            });

            await updateBarrier.Reached.WaitAsync(TimeSpan.FromSeconds(10));

            var createTask = Task.Run(async () =>
            {
                using var scope = p2.CreateScope();
                var writer = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
                return await writer.CreateAsync(
                    new CreateWorkScheduleRequest(Week1Monday, [Shift(seed.DriverLightId, Week1Monday, "MORNING")]),
                    seed.AdminAccountId);
            });

            await WaitForLockWaitAsync(owned.ConnectionString);
            updateBarrier.Release();

            var updated = await updateTask;
            Assert.Equal("HEAVY_2500", updated.VehicleTypeCode);
            await Assert.ThrowsAsync<BusinessRuleException>(() => createTask);
            Assert.Equal(0, await ScalarLongAsync(owned.ConnectionString, "SELECT COUNT(*) FROM public.work_schedules"));
            Assert.Equal(0, await ScalarLongAsync(owned.ConnectionString, "SELECT COUNT(*) FROM public.work_schedule_entries"));
        }
    }

    [DbUpFact]
    public async Task AddUpdateAndPublishRaceWithVehicleChangeInBothOrders()
    {
        // AddEntry (first) vs UpdateDriver (second)
        using (var owned = new DatabaseMigrationTests.OwnedDatabase())
        {
            var seed = await BootstrapAndSeedAsync(owned);
            var clock = new MutableClock(BaseNowUtc);
            var barrier = new SignalOnSqlInterceptor(
                sql => sql.Contains("vehicle_types", StringComparison.OrdinalIgnoreCase),
                pauseAfterRead: true);

            await using var pSetup = BuildProvider(owned.ConnectionString, clock);
            long scheduleId;
            using (var scope = pSetup.CreateScope())
            {
                var w = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
                scheduleId = (await w.CreateAsync(
                    new CreateWorkScheduleRequest(Week1Monday, [Shift(seed.DriverPeerId, Week1Monday, "MORNING")]),
                    seed.AdminAccountId)).Schedule!.Id;
            }

            await using var p1 = BuildProvider(owned.ConnectionString, clock, barrier);
            await using var p2 = BuildProvider(owned.ConnectionString, clock);

            var addTask = Task.Run(async () =>
            {
                using var scope = p1.CreateScope();
                var w = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
                return await w.AddEntryAsync(
                    scheduleId,
                    new AddWorkScheduleEntryRequest(Shift(seed.DriverLightId, Week1Monday, "MORNING")),
                    seed.AdminAccountId);
            });

            await barrier.Reached.WaitAsync(TimeSpan.FromSeconds(10));

            var updateDriverTask = Task.Run(async () =>
            {
                using var scope = p2.CreateScope();
                var d = scope.ServiceProvider.GetRequiredService<IDriverManagementService>();
                return await d.UpdateDriverAsync(
                    seed.DriverLightId,
                    BuildUpdateRequest(seed.DriverLightId, seed.EdgeHeavyId, "0901000001"),
                    seed.AdminAccountId);
            });

            await WaitForLockWaitAsync(owned.ConnectionString);
            barrier.Release();

            await addTask;
            await Assert.ThrowsAsync<ConflictException>(() => updateDriverTask);
        }

        // UpdateDriver (first) vs Publish (second)
        using (var owned = new DatabaseMigrationTests.OwnedDatabase())
        {
            var seed = await BootstrapAndSeedAsync(owned);
            var clock = new MutableClock(BaseNowUtc);
            var barrier = new SignalOnSqlInterceptor(
                sql => sql.Contains("FROM accounts WHERE account_id", StringComparison.OrdinalIgnoreCase)
                    && sql.Contains("FOR UPDATE", StringComparison.OrdinalIgnoreCase),
                pauseAfterRead: true);

            await using var pSetup = BuildProvider(owned.ConnectionString, clock);
            long scheduleId;
            long rowVersion;
            long entryId;
            long entryVersion;
            using (var scope = pSetup.CreateScope())
            {
                var w = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
                var week = await w.CreateAsync(
                    new CreateWorkScheduleRequest(Week1Monday, [Shift(seed.DriverPeerId, Week1Monday, "MORNING")]),
                    seed.AdminAccountId);
                scheduleId = week.Schedule!.Id;
                rowVersion = week.Schedule.RowVersion;
                entryId = week.Entries[0].Id;
                entryVersion = week.Entries[0].RowVersion;
            }

            // UpdateEntry (first) vs UpdateDriver (second) with target driver reassignment.
            var updateEntryBarrier = new SignalOnSqlInterceptor(
                sql => sql.Contains("vehicle_types", StringComparison.OrdinalIgnoreCase),
                pauseAfterRead: true);
            await using var pUpdate = BuildProvider(owned.ConnectionString, clock, updateEntryBarrier);
            await using var pDriver = BuildProvider(owned.ConnectionString, clock);

            var reassignTask = Task.Run(async () =>
            {
                using var scope = pUpdate.CreateScope();
                var w = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
                return await w.UpdateEntryAsync(
                    scheduleId,
                    entryId,
                    new UpdateWorkScheduleEntryRequest(entryVersion, Shift(seed.DriverLightId, Week1Monday, "MORNING")),
                    seed.AdminAccountId);
            });

            await updateEntryBarrier.Reached.WaitAsync(TimeSpan.FromSeconds(10));

            var switchVehicleTask = Task.Run(async () =>
            {
                using var scope = pDriver.CreateScope();
                var d = scope.ServiceProvider.GetRequiredService<IDriverManagementService>();
                return await d.UpdateDriverAsync(
                    seed.DriverLightId,
                    BuildUpdateRequest(seed.DriverLightId, seed.EdgeHeavyId, "0901000001"),
                    seed.AdminAccountId);
            });

            await WaitForLockWaitAsync(owned.ConnectionString);
            updateEntryBarrier.Release();

            var reassigned = await reassignTask;
            Assert.Equal(seed.DriverLightId, reassigned.Entries[0].DriverId);
            await Assert.ThrowsAsync<ConflictException>(() => switchVehicleTask);

            // Publish (second) vs UpdateDriver (first, holding driver FOR UPDATE before reading schedule entries).
            await using var pDriverFirst = BuildProvider(owned.ConnectionString, clock, barrier);
            await using var pPublishSecond = BuildProvider(owned.ConnectionString, clock);

            var driverFirstTask = Task.Run(async () =>
            {
                using var scope = pDriverFirst.CreateScope();
                var d = scope.ServiceProvider.GetRequiredService<IDriverManagementService>();
                return await d.UpdateDriverAsync(
                    seed.DriverLightId,
                    BuildUpdateRequest(seed.DriverLightId, seed.EdgeHeavyId, "0901000001"),
                    seed.AdminAccountId);
            });

            await barrier.Reached.WaitAsync(TimeSpan.FromSeconds(10));

            var publishTask = Task.Run(async () =>
            {
                using var scope = pPublishSecond.CreateScope();
                var w = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
                return await w.PublishAsync(
                    scheduleId,
                    new PublishWorkScheduleRequest(rowVersion),
                    seed.AdminAccountId);
            });

            await WaitForLockWaitAsync(owned.ConnectionString);
            barrier.Release();

            await Assert.ThrowsAsync<ConflictException>(() => driverFirstTask);
            var publishedWeek = await publishTask;
            Assert.Equal("PUBLISHED", publishedWeek.Schedule!.Status);
            Assert.Equal(seed.DriverLightId, publishedWeek.Entries[0].DriverId);
            Assert.Equal(scheduleId, publishedWeek.Schedule.Id);
        }

        // Publish (first, holding driver FOR UPDATE) vs UpdateDriver (second)
        using (var owned = new DatabaseMigrationTests.OwnedDatabase())
        {
            var seed = await BootstrapAndSeedAsync(owned);
            var clock = new MutableClock(BaseNowUtc);
            await using var pSetup = BuildProvider(owned.ConnectionString, clock);
            long scheduleId;
            long rowVersion;
            using (var scope = pSetup.CreateScope())
            {
                var w = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
                var week = await w.CreateAsync(
                    new CreateWorkScheduleRequest(Week1Monday, [Shift(seed.DriverLightId, Week1Monday, "MORNING")]),
                    seed.AdminAccountId);
                scheduleId = week.Schedule!.Id;
                rowVersion = week.Schedule.RowVersion;
            }

            var barrier = new SignalOnSqlInterceptor(
                sql => sql.Contains("vehicle_types", StringComparison.OrdinalIgnoreCase),
                pauseAfterRead: true);
            await using var p1 = BuildProvider(owned.ConnectionString, clock, barrier);
            await using var p2 = BuildProvider(owned.ConnectionString, clock);

            var publishTask = Task.Run(async () =>
            {
                using var scope = p1.CreateScope();
                var w = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
                return await w.PublishAsync(
                    scheduleId,
                    new PublishWorkScheduleRequest(rowVersion),
                    seed.AdminAccountId);
            });

            await barrier.Reached.WaitAsync(TimeSpan.FromSeconds(10));

            var updateDriverTask = Task.Run(async () =>
            {
                using var scope = p2.CreateScope();
                var d = scope.ServiceProvider.GetRequiredService<IDriverManagementService>();
                return await d.UpdateDriverAsync(
                    seed.DriverLightId,
                    BuildUpdateRequest(seed.DriverLightId, seed.EdgeHeavyId, "0901000001"),
                    seed.AdminAccountId);
            });

            await WaitForLockWaitAsync(owned.ConnectionString);
            barrier.Release();

            Assert.Equal("PUBLISHED", (await publishTask).Schedule!.Status);
            await Assert.ThrowsAsync<ConflictException>(() => updateDriverTask);
        }
    }

    [DbUpFact]
    public async Task UpdateDriverFirstBlocksAddEntryAndUpdateEntry()
    {
        // Order 2 for AddEntry: UpdateDriver locks driver first -> AddEntry waits then gets BusinessRuleException.
        using (var owned = new DatabaseMigrationTests.OwnedDatabase())
        {
            var seed = await BootstrapAndSeedAsync(owned);
            var clock = new MutableClock(BaseNowUtc);
            long scheduleId;

            await using var pSetup = BuildProvider(owned.ConnectionString, clock);
            using (var scope = pSetup.CreateScope())
            {
                var w = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
                scheduleId = (await w.CreateAsync(
                    new CreateWorkScheduleRequest(Week1Monday, [Shift(seed.DriverPeerId, Week1Monday, "MORNING")]),
                    seed.AdminAccountId)).Schedule!.Id;
            }

            var barrier = new SignalOnSqlInterceptor(
                sql => sql.Contains("FROM accounts WHERE account_id", StringComparison.OrdinalIgnoreCase)
                    && sql.Contains("FOR UPDATE", StringComparison.OrdinalIgnoreCase),
                pauseAfterRead: true);
            await using var pDriver = BuildProvider(owned.ConnectionString, clock, barrier);
            await using var pSchedule = BuildProvider(owned.ConnectionString, clock);

            var driverTask = Task.Run(async () =>
            {
                using var scope = pDriver.CreateScope();
                var d = scope.ServiceProvider.GetRequiredService<IDriverManagementService>();
                return await d.UpdateDriverAsync(
                    seed.DriverLightId,
                    BuildUpdateRequest(seed.DriverLightId, seed.EdgeHeavyId, "0901000001"),
                    seed.AdminAccountId);
            });

            await barrier.Reached.WaitAsync(TimeSpan.FromSeconds(10));

            var addTask = Task.Run(async () =>
            {
                using var scope = pSchedule.CreateScope();
                var w = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
                return await w.AddEntryAsync(
                    scheduleId,
                    new AddWorkScheduleEntryRequest(Shift(seed.DriverLightId, Week1Monday, "MORNING")),
                    seed.AdminAccountId);
            });

            await WaitForLockWaitAsync(owned.ConnectionString);
            barrier.Release();

            var updated = await driverTask;
            Assert.Equal("HEAVY_2500", updated.VehicleTypeCode);
            await Assert.ThrowsAsync<BusinessRuleException>(() => addTask);
            Assert.Equal(1, await ScalarLongAsync(
                owned.ConnectionString,
                "SELECT COUNT(*) FROM public.work_schedule_entries WHERE work_schedule_id = @id",
                ("id", scheduleId)));
        }

        // Order 2 for UpdateEntry: UpdateDriver locks target driver first -> UpdateEntry waits then gets BusinessRuleException.
        using (var owned = new DatabaseMigrationTests.OwnedDatabase())
        {
            var seed = await BootstrapAndSeedAsync(owned);
            var clock = new MutableClock(BaseNowUtc);
            long scheduleId;
            long entryId;
            long entryVersion;

            await using var pSetup = BuildProvider(owned.ConnectionString, clock);
            using (var scope = pSetup.CreateScope())
            {
                var w = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
                var week = await w.CreateAsync(
                    new CreateWorkScheduleRequest(Week1Monday, [Shift(seed.DriverPeerId, Week1Monday, "MORNING")]),
                    seed.AdminAccountId);
                scheduleId = week.Schedule!.Id;
                entryId = week.Entries[0].Id;
                entryVersion = week.Entries[0].RowVersion;
            }

            var barrier = new SignalOnSqlInterceptor(
                sql => sql.Contains("FROM accounts WHERE account_id", StringComparison.OrdinalIgnoreCase)
                    && sql.Contains("FOR UPDATE", StringComparison.OrdinalIgnoreCase),
                pauseAfterRead: true);
            await using var pDriver = BuildProvider(owned.ConnectionString, clock, barrier);
            await using var pSchedule = BuildProvider(owned.ConnectionString, clock);

            var driverTask = Task.Run(async () =>
            {
                using var scope = pDriver.CreateScope();
                var d = scope.ServiceProvider.GetRequiredService<IDriverManagementService>();
                return await d.UpdateDriverAsync(
                    seed.DriverLightId,
                    BuildUpdateRequest(seed.DriverLightId, seed.EdgeHeavyId, "0901000001"),
                    seed.AdminAccountId);
            });

            await barrier.Reached.WaitAsync(TimeSpan.FromSeconds(10));

            var updateEntryTask = Task.Run(async () =>
            {
                using var scope = pSchedule.CreateScope();
                var w = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
                return await w.UpdateEntryAsync(
                    scheduleId,
                    entryId,
                    new UpdateWorkScheduleEntryRequest(entryVersion, Shift(seed.DriverLightId, Week1Monday, "MORNING")),
                    seed.AdminAccountId);
            });

            await WaitForLockWaitAsync(owned.ConnectionString);
            barrier.Release();

            var updated = await driverTask;
            Assert.Equal("HEAVY_2500", updated.VehicleTypeCode);
            await Assert.ThrowsAsync<BusinessRuleException>(() => updateEntryTask);
            Assert.Equal(seed.DriverPeerId, await ScalarLongAsync(
                owned.ConnectionString,
                "SELECT driver_id FROM public.work_schedule_entries WHERE work_schedule_entry_id = @id",
                ("id", entryId)));
        }
    }

    [DbUpFact]
    public async Task ConcurrentTwoDriverReassignmentAndMultiDriverCreatesAcrossWeeksDoNotDeadlock()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        var seed = await BootstrapAndSeedAsync(owned);
        var clock = new MutableClock(BaseNowUtc);

        await using var p1 = BuildProvider(owned.ConnectionString, clock);
        await using var p2 = BuildProvider(owned.ConnectionString, clock);

        // Two multi-driver Creates across distinct weeks specifying opposite input orders [A, B] vs [B, A].
        var createA = Task.Run(async () =>
        {
            using var scope = p1.CreateScope();
            var w = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
            return await w.CreateAsync(
                new CreateWorkScheduleRequest(
                    Week1Monday,
                    [
                        Shift(seed.DriverLightId, Week1Monday, "MORNING"),
                        Shift(seed.DriverPeerId, Week1Monday, "AFTERNOON")
                    ]),
                seed.AdminAccountId);
        });
        var createB = Task.Run(async () =>
        {
            using var scope = p2.CreateScope();
            var w = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
            return await w.CreateAsync(
                new CreateWorkScheduleRequest(
                    Week2Monday,
                    [
                        Shift(seed.DriverPeerId, Week2Monday, "MORNING"),
                        Shift(seed.DriverLightId, Week2Monday, "AFTERNOON")
                    ]),
                seed.AdminAccountId);
        });

        var weeks = await Task.WhenAll(createA, createB);
        var w1 = weeks[0];
        var w2 = weeks[1];
        var e1 = Assert.Single(w1.Entries, e => e.DriverId == seed.DriverLightId);
        var e2 = Assert.Single(w2.Entries, e => e.DriverId == seed.DriverPeerId);

        // Concurrently swap DriverLight <-> DriverPeer across Week 1 and Week 2 on non-overlapping days.
        var swap1 = Task.Run(async () =>
        {
            using var scope = p1.CreateScope();
            var w = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
            return await w.UpdateEntryAsync(
                w1.Schedule!.Id,
                e1.Id,
                new UpdateWorkScheduleEntryRequest(e1.RowVersion, Shift(seed.DriverPeerId, Week1Monday.AddDays(1), "AFTERNOON")),
                seed.AdminAccountId);
        });
        var swap2 = Task.Run(async () =>
        {
            using var scope = p2.CreateScope();
            var w = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
            return await w.UpdateEntryAsync(
                w2.Schedule!.Id,
                e2.Id,
                new UpdateWorkScheduleEntryRequest(e2.RowVersion, Shift(seed.DriverLightId, Week2Monday.AddDays(1), "AFTERNOON")),
                seed.AdminAccountId);
        });

        await Task.WhenAll(swap1, swap2);

        // Verify stale RowVersion check still raises ConflictException.
        using var verifyScope = p1.CreateScope();
        var writer = verifyScope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
        await Assert.ThrowsAsync<ConflictException>(() => writer.UpdateEntryAsync(
            w1.Schedule!.Id,
            e1.Id,
            new UpdateWorkScheduleEntryRequest(e1.RowVersion, Shift(seed.DriverLightId, Week1Monday, "MORNING")),
            seed.AdminAccountId));
    }

    [DbUpFact]
    public async Task UpdateDriverTemporalBoundariesAndUnchangedVehicleEnforced()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        var seed = await BootstrapAndSeedAsync(owned);
        var clock = new MutableClock(BaseNowUtc);

        await using var provider = BuildProvider(owned.ConnectionString, clock);
        var shiftStart = new DateTimeOffset(Week1Monday.ToDateTime(new TimeOnly(6, 0)), VietnamOffset).ToUniversalTime();
        var shiftEnd = new DateTimeOffset(Week1Monday.ToDateTime(new TimeOnly(14, 0)), VietnamOffset).ToUniversalTime();

        using (var scope = provider.CreateScope())
        {
            var writer = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
            await writer.CreateAsync(
                new CreateWorkScheduleRequest(Week1Monday, [Shift(seed.DriverLightId, Week1Monday, "MORNING")]),
                seed.AdminAccountId);
        }

        // Exact start boundary (StartAt == now -> EndAt > now) MUST reject.
        clock.Current = shiftStart;
        using (var scope = provider.CreateScope())
        {
            var drivers = scope.ServiceProvider.GetRequiredService<IDriverManagementService>();
            await Assert.ThrowsAsync<ConflictException>(() => drivers.UpdateDriverAsync(
                seed.DriverLightId,
                BuildUpdateRequest(seed.DriverLightId, seed.EdgeHeavyId, "0901000001"),
                seed.AdminAccountId));
        }

        // Ongoing shift (StartAt < now < EndAt) MUST reject.
        clock.Current = shiftStart.AddHours(2);
        using (var scope = provider.CreateScope())
        {
            var drivers = scope.ServiceProvider.GetRequiredService<IDriverManagementService>();
            await Assert.ThrowsAsync<ConflictException>(() => drivers.UpdateDriverAsync(
                seed.DriverLightId,
                BuildUpdateRequest(seed.DriverLightId, seed.EdgeHeavyId, "0901000001"),
                seed.AdminAccountId));
        }

        // Exact end boundary (EndAt == now) MUST allow.
        clock.Current = shiftEnd;
        using (var scope = provider.CreateScope())
        {
            var drivers = scope.ServiceProvider.GetRequiredService<IDriverManagementService>();
            var updated = await drivers.UpdateDriverAsync(
                seed.DriverLightId,
                BuildUpdateRequest(seed.DriverLightId, seed.EdgeHeavyId, "0901000001"),
                seed.AdminAccountId);
            Assert.Equal("HEAVY_2500", updated.VehicleTypeCode);
        }

        // Driver now has a legacy heavy morning shift in Week1 (completed). Unchanged vehicle edit stays allowed.
        clock.Current = shiftEnd.AddHours(1);
        using (var scope = provider.CreateScope())
        {
            var drivers = scope.ServiceProvider.GetRequiredService<IDriverManagementService>();
            var updated = await drivers.UpdateDriverAsync(
                seed.DriverLightId,
                BuildUpdateRequest(seed.DriverLightId, seed.EdgeHeavyId, "0901000001", fullName: "Tài xế Light Renamed"),
                seed.AdminAccountId);
            Assert.Equal("Tài xế Light Renamed", updated.FullName);
        }

        // Add a future morning shift for DriverPeer (light), advance past end -> historical completed shift allows switch.
        clock.Current = BaseNowUtc;
        using (var scope = provider.CreateScope())
        {
            var writer = scope.ServiceProvider.GetRequiredService<IWorkScheduleWriteService>();
            await writer.CreateAsync(
                new CreateWorkScheduleRequest(Week3Monday, [Shift(seed.DriverPeerId, Week3Monday, "MORNING")]),
                seed.AdminAccountId);
        }

        clock.Current = new DateTimeOffset(Week3Monday.ToDateTime(new TimeOnly(15, 0)), VietnamOffset).ToUniversalTime();
        using (var scope = provider.CreateScope())
        {
            var drivers = scope.ServiceProvider.GetRequiredService<IDriverManagementService>();
            var updated = await drivers.UpdateDriverAsync(
                seed.DriverPeerId,
                BuildUpdateRequest(seed.DriverPeerId, seed.LargeHeavyId, "0901000007"),
                seed.AdminAccountId);
            Assert.Equal("HEAVY_3500", updated.VehicleTypeCode);
        }
    }

    [DbUpFact]
    public async Task AuditLogRepeatableReadSnapshotIsolatesConcurrentInsert()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        var seed = await BootstrapAndSeedAsync(owned);
        var now = DateTimeOffset.UtcNow;
        var clock = new MutableClock(now);

        await ExecSqlAsync(
            owned.ConnectionString,
            """
            INSERT INTO public.audit_logs(actor_account_id, actor_type, action, entity_type, entity_id, description, metadata, created_at)
            VALUES
                (@admin, 'ADMIN', 'TEST_WILDCARD', 'SYSTEM', 1, 'Discount 100%_exact', '{"api_key":"secret-123","safe":"ok"}'::jsonb, @ts1),
                (NULL, 'SYSTEM', 'SYS_TICK', 'SYSTEM', NULL, 'Background tick', NULL, @ts2);
            """,
            ("admin", seed.AdminAccountId),
            ("ts1", now.AddMinutes(-2).ToUniversalTime()),
            ("ts2", now.AddMinutes(-1).ToUniversalTime()));

        var countBarrier = new SignalOnSqlInterceptor(
            sql => sql.Contains("count(*)", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("audit_logs", StringComparison.OrdinalIgnoreCase),
            pauseAfterRead: true);

        await using var provider = BuildProvider(owned.ConnectionString, clock, countBarrier);
        var queryTask = Task.Run(async () =>
        {
            using var scope = provider.CreateScope();
            var auditService = scope.ServiceProvider.GetRequiredService<IAuditLogReadService>();
            return await auditService.GetPageAsync(new AuditLogQuery(Page: 1, PageSize: 20));
        });

        await countBarrier.Reached.WaitAsync(TimeSpan.FromSeconds(10));

        // Insert and commit a brand-new row from an independent connection AFTER CountAsync ran.
        await ExecSqlAsync(
            owned.ConnectionString,
            """
            INSERT INTO public.audit_logs(actor_account_id, actor_type, action, entity_type, entity_id, description, created_at)
            VALUES (NULL, 'CUSTOMER_EMAIL', 'LATE_ROW', 'CUSTOMER', 99, 'Concurrent insert after count', @ts);
            """,
            ("ts", now.ToUniversalTime()));

        countBarrier.Release();
        var snapshot = await queryTask;

        // RepeatableRead keeps Total and Items strictly consistent with the pre-insert snapshot.
        Assert.Equal(2, snapshot.Total);
        Assert.Equal(2, snapshot.Items.Count);
        Assert.DoesNotContain(snapshot.Items, x => x.Action == "LATE_ROW");

        // Fresh query sees the committed concurrent insert, literal wildcard search, and redaction.
        using (var scope = provider.CreateScope())
        {
            var auditService = scope.ServiceProvider.GetRequiredService<IAuditLogReadService>();
            var wildcard = await auditService.GetPageAsync(new AuditLogQuery(Search: "%_"));
            Assert.Equal(1, wildcard.Total);
            Assert.Equal("TEST_WILDCARD", Assert.Single(wildcard.Items).Action);

            var detail = await auditService.GetByIdAsync(wildcard.Items[0].Id);
            Assert.NotNull(detail);
            Assert.NotNull(detail!.MetadataJson);
            Assert.DoesNotContain("secret-123", detail.MetadataJson);
            Assert.Contains(AuditLogQueryConstants.RedactedValue, detail.MetadataJson);
            Assert.Contains("\"safe\": \"ok\"", detail.MetadataJson);
        }
    }

    private static WorkScheduleEntryInput Shift(long driverId, DateOnly day, string shiftType)
    {
        var (startHour, endHour, endDayOffset) = shiftType switch
        {
            "MORNING" => (6, 14, 0),
            "AFTERNOON" => (14, 22, 0),
            "NIGHT" => (22, 6, 1),
            _ => throw new ArgumentOutOfRangeException(nameof(shiftType))
        };

        var start = new DateTimeOffset(day.ToDateTime(new TimeOnly(startHour, 0)), VietnamOffset);
        var end = new DateTimeOffset(day.AddDays(endDayOffset).ToDateTime(new TimeOnly(endHour, 0)), VietnamOffset);
        return new WorkScheduleEntryInput(driverId, "SHIFT", shiftType, start, end, null);
    }

    private static WorkScheduleEntryInput Leave(long driverId, DateOnly day) =>
        new(
            driverId,
            "LEAVE",
            null,
            new DateTimeOffset(day.ToDateTime(new TimeOnly(8, 0)), VietnamOffset),
            new DateTimeOffset(day.ToDateTime(new TimeOnly(17, 0)), VietnamOffset),
            "Nghỉ phép");

    private static WorkScheduleEntryInput DayOff(long driverId, DateOnly day) =>
        new(
            driverId,
            "DAY_OFF",
            null,
            new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), VietnamOffset),
            new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), VietnamOffset).AddDays(1).AddTicks(-10),
            "Nghỉ lễ");

    private static UpdateDriverRequest BuildUpdateRequest(
        long driverId,
        long? vehicleTypeId,
        string phone,
        string? fullName = null) =>
        new()
        {
            FullName = fullName ?? $"Driver {driverId}",
            Phone = phone,
            Email = $"driver-{driverId}@example.invalid",
            LicenseNumber = $"{driverId:D12}",
            LicenseExpiresAt = new DateOnly(2105, 12, 31),
            VehicleTypeId = vehicleTypeId,
            EmploymentStatus = "ACTIVE",
            HiredAt = new DateOnly(2025, 1, 1)
        };

    private static ServiceProvider BuildProvider(
        string connectionString,
        TimeProvider clock,
        IInterceptor? interceptor = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = connectionString,
                ["Jwt:Issuer"] = "logistics-tests",
                ["Jwt:Audience"] = "logistics-tests",
                ["Jwt:SigningKey"] = "test-signing-key-at-least-32-characters-long",
                ["Jwt:AccessTokenMinutes"] = "15",
                ["Jwt:PasswordChangeTokenMinutes"] = "15",
                ["Jwt:RefreshTokenDays"] = "7",
                ["Smtp:Host"] = "localhost",
                ["Smtp:Port"] = "25",
                ["Smtp:Username"] = "u",
                ["Smtp:Password"] = "p",
                ["Smtp:FromEmail"] = "test@example.invalid",
                ["CustomerEmailVerification:VerificationUrl"] = "https://example.invalid/verify",
                ["CustomerEmailVerification:TokenLifetimeHours"] = "24"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(config, validateSmtpOnStart: false);
        services.RemoveAll<TimeProvider>();
        services.AddSingleton(clock);

        if (interceptor is not null)
        {
            services.RemoveAll<DbContextOptions<LogisticsDbContext>>();
            services.AddDbContext<LogisticsDbContext>(options =>
                options.UseNpgsql(connectionString).AddInterceptors(interceptor));
        }

        return services.BuildServiceProvider();
    }

    private static async Task<SeedData> BootstrapAndSeedAsync(DatabaseMigrationTests.OwnedDatabase owned)
    {
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var cs = owned.ConnectionString;

        var adminId = await ScalarLongAsync(
            cs,
            """
            INSERT INTO public.accounts(username, password_hash, role, must_change_password)
            VALUES ('sched-admin', repeat('x', 60), 'ADMIN', false)
            RETURNING account_id;
            """);

        var lightVanId = await InsertVehicleTypeAsync(cs, "LIGHT_VAN", "Van nhẹ", 900m, 5m);
        var edgeLightId = await InsertVehicleTypeAsync(cs, "LIGHT_2499", "Xe 2499.999kg", 2499.999m, 14m);
        var edgeHeavyId = await InsertVehicleTypeAsync(cs, "HEAVY_2500", "Xe 2500kg", 2500m, 16m);
        var largeHeavyId = await InsertVehicleTypeAsync(cs, "HEAVY_3500", "Xe 3500kg", 3500m, 20m);
        var codeFallbackId = await InsertVehicleTypeAsync(cs, "truck_2_5t", "Fallback 2.5T", 1800m, 12m);

        var dLight = await InsertDriverAsync(cs, 1, lightVanId, "0901000001");
        var dEdgeLight = await InsertDriverAsync(cs, 2, edgeLightId, "0901000002");
        var dEdgeHeavy = await InsertDriverAsync(cs, 3, edgeHeavyId, "0901000003");
        var dLargeHeavy = await InsertDriverAsync(cs, 4, largeHeavyId, "0901000004");
        var dFallback = await InsertDriverAsync(cs, 5, codeFallbackId, "0901000005");
        var dNull = await InsertDriverAsync(cs, 6, null, "0901000006");
        var dPeer = await InsertDriverAsync(cs, 7, lightVanId, "0901000007");

        return new SeedData(
            adminId,
            lightVanId,
            edgeLightId,
            edgeHeavyId,
            largeHeavyId,
            codeFallbackId,
            dLight,
            dEdgeLight,
            dEdgeHeavy,
            dLargeHeavy,
            dFallback,
            dNull,
            dPeer);
    }

    private static Task<long> InsertVehicleTypeAsync(
        string connectionString,
        string code,
        string name,
        decimal maxWeightKg,
        decimal maxVolumeM3) =>
        ScalarLongAsync(
            connectionString,
            """
            INSERT INTO public.vehicle_types(vehicle_type_code, vehicle_type_name, maximum_weight_kg, maximum_volume_m3, is_active)
            VALUES (@code, @name, @w, @v, true)
            RETURNING vehicle_type_id;
            """,
            ("code", code),
            ("name", name),
            ("w", maxWeightKg),
            ("v", maxVolumeM3));

    private static async Task<long> InsertDriverAsync(
        string connectionString,
        int index,
        long? vehicleTypeId,
        string phone)
    {
        var accountId = await ScalarLongAsync(
            connectionString,
            """
            INSERT INTO public.accounts(username, password_hash, role, must_change_password, status)
            VALUES (@u, repeat('x', 60), 'DRIVER', false, 'ACTIVE')
            RETURNING account_id;
            """,
            ("u", $"drv-seed-{index}@example.invalid"));

        var driverId = await ScalarLongAsync(
            connectionString,
            """
            INSERT INTO public.drivers(account_id, vehicle_type_id, driver_code, full_name, phone, email, license_number, license_expires_at, employment_status, hired_at)
            VALUES (@acc, @vt, @code, @name, @phone, @email, @lic, DATE '2105-12-31', 'ACTIVE', DATE '2025-01-01')
            RETURNING driver_id;
            """,
            ("acc", accountId),
            ("vt", (object?)vehicleTypeId ?? DBNull.Value),
            ("code", $"DRV{index:D6}"),
            ("name", $"Driver {index}"),
            ("phone", phone),
            ("email", $"driver-{index}@example.invalid"),
            ("lic", $"{index:D12}"));

        // Align UpdateDriverRequest helper's LicenseNumber/Email with driver_id.
        await ExecSqlAsync(
            connectionString,
            "UPDATE public.drivers SET email = @email, license_number = @lic WHERE driver_id = @id",
            ("email", $"driver-{driverId}@example.invalid"),
            ("lic", $"{driverId:D12}"),
            ("id", driverId));
        return driverId;
    }

    private static async Task WaitForLockWaitAsync(string connectionString)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var waiting = await ScalarLongAsync(
                connectionString,
                """
                SELECT COUNT(*)
                FROM pg_stat_activity
                WHERE datname = current_database()
                  AND pid <> pg_backend_pid()
                  AND wait_event_type = 'Lock';
                """);
            if (waiting > 0)
            {
                return;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("Timed out waiting for second PostgreSQL connection to block on row lock.");
    }

    private static async Task ExecSqlAsync(
        string connectionString,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarLongAsync(
        string connectionString,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var result = await command.ExecuteScalarAsync();
        return Convert.ToInt64(result);
    }

    private static async Task<string> ScalarStringAsync(
        string connectionString,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var result = await command.ExecuteScalarAsync();
        return Convert.ToString(result) ?? string.Empty;
    }
}
