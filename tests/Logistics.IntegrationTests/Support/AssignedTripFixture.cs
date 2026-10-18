using System.Data;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Logistics.IntegrationTests.Support;

// Seed only within the caller's READ COMMITTED transaction. Rollback removes all
// trip/financial/schedule rows without deleting immutable assignment/audit history.
// This is test setup, not a new trip service or a simulated authorization decision.
internal static class AssignedTripFixture
{
    public static async Task<long> CreateAsync(LogisticsDbContext db, string prefix, long driverId)
    {
        var transaction = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException("Assigned-trip setup requires a rollback transaction.");
        Assert.Equal(IsolationLevel.ReadCommitted, transaction.GetDbTransaction().IsolationLevel);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        async Task<long> Insert(string sql, params (string Name, object Value)[] parameters)
        {
            await using var command = new NpgsqlCommand(sql, connection, (NpgsqlTransaction)transaction.GetDbTransaction());
            foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }

        // 16 chars plus a table suffix fit the schema's 30-character codes.
        var code = prefix[..16];
        var customerId = await Insert("""
            INSERT INTO customers(customer_code, customer_name, customer_type, phone, email, email_verified_at)
            VALUES (@code, 'Fixture Customer', 'INDIVIDUAL', '0901234567', @email, CURRENT_TIMESTAMP)
            RETURNING customer_id
            """, ("code", code + "-customer"), ("email", prefix + "@example.invalid"));
        var requestId = await Insert("""
            INSERT INTO transport_requests(request_code, customer_id, source_type, status, approved_at, total_weight_kg)
            VALUES (@code, @customer, 'MANUAL', 'READY_FOR_DISPATCH', CURRENT_TIMESTAMP, 1)
            RETURNING request_id
            """, ("code", code + "-request"), ("customer", customerId));
        async Task<long> Stop(string type, int sequence) => await Insert("""
            INSERT INTO request_stops(request_id, stop_type, sequence_number, contact_name, contact_phone, address, latitude, longitude)
            VALUES (@request, @type, @sequence, 'Fixture Contact', '0901234567', 'Fixture address', 10, 106)
            RETURNING request_stop_id
            """, ("request", requestId), ("type", type), ("sequence", sequence));
        var pickupId = await Stop("PICKUP", 1); var deliveryId = await Stop("DELIVERY", 2);
        await Insert("""
            INSERT INTO cargo_lots(request_id, pickup_stop_id, delivery_stop_id, cargo_code, cargo_name, quantity, unit, weight_kg)
            VALUES (@request, @pickup, @delivery, @code, 'Fixture Cargo', 1, 'BOX', 1)
            RETURNING cargo_lot_id
            """, ("request", requestId), ("pickup", pickupId), ("delivery", deliveryId), ("code", code + "-cargo"));
        var pricingId = await Insert("""
            INSERT INTO pricing_rules(rule_code, price_per_kg, effective_from)
            VALUES (@code, 100, CURRENT_TIMESTAMP) RETURNING pricing_rule_id
            """, ("code", code + "-pricing"));
        var quotationId = await Insert("""
            INSERT INTO quotations(quotation_number, request_id, pricing_rule_id, version_number, status, subtotal_amount, total_amount, valid_until)
            VALUES (@code, @request, @pricing, 1, 'ACCEPTED', 100, 100, CURRENT_TIMESTAMP + INTERVAL '1 day')
            RETURNING quotation_id
            """, ("code", code + "-quotation"), ("request", requestId), ("pricing", pricingId));
        var contractId = await Insert("""
            INSERT INTO contracts(contract_number, request_id, quotation_id, version_number, status, customer_snapshot,
                total_amount, deposit_percentage, deposit_amount, remaining_amount, accepted_at)
            VALUES (@code, @request, @quotation, 1, 'ACTIVE', '{}', 100, 50, 50, 50, CURRENT_TIMESTAMP)
            RETURNING contract_id
            """, ("code", code + "-contract"), ("request", requestId), ("quotation", quotationId));
        await Insert("""
            INSERT INTO payment_transactions(contract_id, purpose, status, expected_amount, paid_amount, paid_at, provider_reference)
            VALUES (@contract, 'DEPOSIT', 'SUCCESS', 50, 50, CURRENT_TIMESTAMP, @reference)
            RETURNING payment_transaction_id
            """, ("contract", contractId), ("reference", prefix));
        var vehicleId = await Insert("""
            INSERT INTO vehicle_types(vehicle_type_code, vehicle_type_name, maximum_weight_kg, maximum_volume_m3)
            VALUES (@code, @name, 100, 100) RETURNING vehicle_type_id
            """, ("code", code + "-vehicle"), ("name", prefix));
        await Insert("""
            UPDATE drivers SET vehicle_type_id = @vehicle, readiness = 'READY' WHERE driver_id = @driver RETURNING driver_id
            """, ("vehicle", vehicleId), ("driver", driverId));
        // Give each fixture a separate Monday-Sunday period under the weekly unique index.
        var weekOffset = Convert.ToInt32(prefix.Substring(6, 6), 16) % 3000;
        var weekStart = new DateOnly(2030, 1, 7).AddDays(weekOffset * 7);
        var start = new DateTimeOffset(weekStart.ToDateTime(new TimeOnly(6, 0)), TimeSpan.FromHours(7)).ToUniversalTime();
        var end = start.AddHours(8);
        var scheduleId = await Insert("""
            INSERT INTO work_schedules(schedule_code, period_start, period_end, status, published_at)
            VALUES (@code, @periodStart, @periodEnd, 'PUBLISHED', CURRENT_TIMESTAMP)
            RETURNING work_schedule_id
            """, ("code", code + "-schedule"), ("periodStart", weekStart), ("periodEnd", weekStart.AddDays(6)));
        await Insert("""
            INSERT INTO work_schedule_entries(work_schedule_id, driver_id, entry_type, shift_type, start_at, end_at)
            VALUES (@schedule, @driver, 'SHIFT', 'MORNING', @start, @end) RETURNING work_schedule_entry_id
            """, ("schedule", scheduleId), ("driver", driverId), ("start", start), ("end", end));
        var tripId = await Insert("""
            INSERT INTO trips(trip_code, request_id, status, planned_start_at, planned_end_at)
            VALUES (@code, @request, 'ASSIGNED', @start, @end) RETURNING trip_id
            """, ("code", code + "-trip"), ("request", requestId), ("start", start.AddHours(1)), ("end", end.AddHours(-1)));
        var offerId = await Insert("""
            INSERT INTO assignment_offers(trip_id, driver_id, status, offered_at, expires_at, schedule_snapshot)
            VALUES (@trip, @driver, 'ACCEPTED', CURRENT_TIMESTAMP - INTERVAL '1 minute', CURRENT_TIMESTAMP + INTERVAL '1 hour', '{}')
            RETURNING assignment_offer_id
            """, ("trip", tripId), ("driver", driverId));
        await Insert("""
            INSERT INTO trip_assignments(trip_id, driver_id, assignment_offer_id)
            VALUES (@trip, @driver, @offer) RETURNING trip_assignment_id
            """, ("trip", tripId), ("driver", driverId), ("offer", offerId));
        return tripId;
    }
}
