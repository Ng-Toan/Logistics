using System.Text.Json;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.Trips;

namespace Logistics.Infrastructure.AiAssistant;

// The existing jsonb plan columns hold a versioned envelope; no schema migration is necessary.
internal sealed record AiPlanHistory(int SchemaVersion, IReadOnlyList<AiTimePlan> Scenarios)
{
    public static AiPlanHistory Read(string? json)
    {
        if (json is null) return new(2, []);
        using var document = JsonDocument.Parse(json);
        var history = document.RootElement.TryGetProperty("schemaVersion", out _)
            ? AiJson.Read<AiPlanHistory>(json) : new(2, []);
        return history with { Scenarios = history.Scenarios.Where(s => s.IsCurrentPolicy).ToArray() };
    }
    public static PlanningResult? Latest(string? json)
    {
        if (json is null) return null;
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty("schemaVersion", out _)
            ? Read(json).Scenarios.LastOrDefault(plan => !plan.Overrides.AreaOnly)?.Plan : null;
    }
    public static string Append(string? json, AiTimePlan scenario)
    {
        var current = Read(json).Scenarios.Where(s => s.SourceType == scenario.SourceType &&
            s.SourceVersion == scenario.SourceVersion && s.SourceFingerprint == scenario.SourceFingerprint);
        return AiJson.Write(new AiPlanHistory(2, current.Append(scenario).TakeLast(12).ToArray()));
    }
}
