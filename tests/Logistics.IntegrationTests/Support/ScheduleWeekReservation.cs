using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Logistics.IntegrationTests.Support;

// Cooperating fixtures reserve weeks across processes, not just across test threads.
// A lock is acquired before checking existing rows; collisions are retried.
internal sealed class ScheduleWeekReservation(NpgsqlConnection connection, DateOnly week, int count) : IAsyncDisposable
{
    public DateOnly Week { get; } = week;

    public static async Task<ScheduleWeekReservation> CreateAsync(LogisticsDbContext db, int count = 1, DateOnly? preferredWeek = null)
    {
        var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        try
        {
            var week = await FindAsync(connection, null, count, preferredWeek);
            return new ScheduleWeekReservation(connection, week, count);
        }
        catch { await connection.DisposeAsync(); throw; }
    }

    public static Task<DateOnly> InTransactionAsync(LogisticsDbContext db) => FindAsync(
        (NpgsqlConnection)db.Database.GetDbConnection(),
        (NpgsqlTransaction)(db.Database.CurrentTransaction
            ?? throw new InvalidOperationException("A rollback transaction is required.")).GetDbTransaction(), 1);

    private static async Task<DateOnly> FindAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, int count, DateOnly? preferredWeek = null)
    {
        var firstMonday = new DateOnly(2100, 1, 4);
        var offset = preferredWeek is { } preferred
            ? (preferred.DayNumber - firstMonday.DayNumber) / 7
            : Random.Shared.Next(20000);
        for (var attempt = 0; attempt < 20000; attempt++)
        {
            var candidate = firstMonday.AddDays((offset + attempt) % 20000 * 7);
            var locked = new List<DateOnly>();
            var available = true;
            for (var index = 0; index < count; index++)
            {
                var day = candidate.AddDays(index * 7);
                var function = tx is null ? "pg_try_advisory_lock" : "pg_try_advisory_xact_lock";
                await using var command = new NpgsqlCommand($"SELECT {function}(230049, @day)", connection, tx);
                command.Parameters.AddWithValue("day", day.DayNumber);
                if (await command.ExecuteScalarAsync() is not true) { available = false; break; }
                locked.Add(day);
                command.CommandText = "SELECT NOT EXISTS (SELECT 1 FROM public.work_schedules WHERE period_start = @week)";
                command.Parameters.Clear();
                command.Parameters.AddWithValue("week", day);
                if (await command.ExecuteScalarAsync() is not true) { available = false; break; }
            }
            if (available) return candidate;
            if (tx is null)
                foreach (var day in locked) await UnlockAsync(connection, day);
        }
        throw new InvalidOperationException("No unoccupied test schedule weeks could be reserved.");
    }

    private static async Task UnlockAsync(NpgsqlConnection connection, DateOnly day)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(230049, @day)", connection);
        command.Parameters.AddWithValue("day", day.DayNumber);
        await command.ExecuteScalarAsync();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            for (var index = 0; index < count; index++) await UnlockAsync(connection, Week.AddDays(index * 7));
        }
        finally { await connection.DisposeAsync(); }
    }
}
