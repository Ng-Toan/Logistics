using System.Text.Json.Nodes;
using Logistics.Contracts.TransportRequests;
using Logistics.Infrastructure.AiAssistant;
using Microsoft.EntityFrameworkCore;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed partial class AiAnalysisWorkflowTests
{
    [Log36PostgreSqlFact]
    public async Task DriverSetRequiresWholeExecutionShiftAndStillRejectsOverweightAndExpiredLicense()
    {
        await using var db = fixture.Db(); var c = await Prepared(db); var routes = new Routes();
        var prefix = "SH-" + Guid.NewGuid().ToString("N")[..9];
        // 1: shift only contains start; 2: in shift but too light; 3: eligible;
        // 4: in shift but expired license. All identities/data belong to this disposable fixture.
        for (var i = 1; i <= 4; i++)
        {
            var code = prefix + i; var phone = "09" + Random.Shared.Next(0, 100000000).ToString("D8");
            var kg = i == 2 ? 100 : 2500;
            var begin = DateTimeOffset.Parse(i == 1 ? "2030-01-07T06:00:00+07:00" : "2030-01-07T14:00:00+07:00").ToUniversalTime();
            var end = DateTimeOffset.Parse(i == 1 ? "2030-01-07T14:00:00+07:00" : "2030-01-07T22:00:00+07:00").ToUniversalTime();
            var shift = i == 1 ? "MORNING" : "AFTERNOON";
            var license = new DateOnly(i == 4 ? 2029 : 2031, 1, 1);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH a AS (
                  INSERT INTO accounts(username,password_hash,role,status,must_change_password)
                  VALUES({code},repeat('x',60),'DRIVER','ACTIVE',false) RETURNING account_id
                ), v AS (
                  INSERT INTO vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3,is_active)
                  VALUES({code},{"Xe " + code},{kg},1,true) RETURNING vehicle_type_id
                ), d AS (
                  INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at)
                  SELECT account_id,vehicle_type_id,{code},{code},{phone},{code},{license} FROM a,v RETURNING driver_id
                ), inserted AS (
                  INSERT INTO work_schedules(schedule_code,period_start,period_end,status,published_at)
                  VALUES({code},'2030-01-07','2030-01-13','PUBLISHED',CURRENT_TIMESTAMP)
                  ON CONFLICT DO NOTHING RETURNING work_schedule_id
                ), s AS (
                  SELECT work_schedule_id FROM inserted UNION ALL
                  SELECT work_schedule_id FROM work_schedules WHERE period_start='2030-01-07' AND period_end='2030-01-13'
                    AND NOT EXISTS(SELECT 1 FROM inserted)
                ) INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at)
                  SELECT work_schedule_id,driver_id,'SHIFT',{shift},{begin},{end} FROM d,s
                """);
        }
        var node = JsonNode.Parse(AiJson.Write(c.Proposal!.Payload))!;
        node["requestedPickupAt"] = DateTimeOffset.Parse("2030-01-07T14:00:00+07:00");
        node["cargoLots"]![0]!["volumeM3"] = 99999;
        c = await fixture.Service(db, Good("Drivers")).EditAsync(c.Id, new(c.Proposal.Version,
            AiJson.Read<CreateTransportRequestDraftRequest>(node.ToJsonString())), None);
        c = await Ask(fixture.Service(db, Good("Drivers"), routes: routes, depot: new()
            { Latitude = 10.77m, Longitude = 106.69m, VerificationSource = "synthetic only" }), c, "Kiểm tra tài xế");
        var result = Assert.Single(c.Cards!, k => k.Kind == "TransportPlan").Data.Plan!;
        var a = result.Assessment!;
        Assert.DoesNotContain(a.Drivers, d => d.Code == prefix + "1"); Assert.True(a.OutsideShiftCount >= 1);
        Assert.Equal("Ineligible", Assert.Single(a.Drivers, d => d.Code == prefix + "2").Outcome);
        Assert.Contains(Assert.Single(a.Drivers, d => d.Code == prefix + "2").Reasons, r => r.Contains("kg"));
        Assert.Equal("Eligible", Assert.Single(a.Drivers, d => d.Code == prefix + "3").Outcome);
        Assert.Equal("Ineligible", Assert.Single(a.Drivers, d => d.Code == prefix + "4").Outcome);
        Assert.Contains(Assert.Single(a.Drivers, d => d.Code == prefix + "4").Reasons, r => r.Contains("Giấy phép"));
        Assert.Equal(1800, result.Plan.BufferSeconds); Assert.Equal(result.Plan.CompletionAt!.Value.AddMinutes(30), result.Plan.OccupiedUntil);
        Assert.All(a.Drivers, d => Assert.DoesNotContain(d.Reasons, r => r.Contains("thể tích") || r.Contains("m³")));
    }
}
