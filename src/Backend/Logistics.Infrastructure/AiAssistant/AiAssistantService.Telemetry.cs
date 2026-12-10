using Logistics.Application.AiAssistant;
using Logistics.Contracts.AiAssistant;
using Logistics.Domain.Entities;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.AiAssistant;

internal sealed partial class AiAssistantService
{
    private async Task CheckpointAsync(Guid turn, IReadOnlyList<AiInvocation> records)
    {
        // Separate context/connection; no transaction or conversation lock spans provider I/O.
        // A bounded best-effort checkpoint cannot participate in request/audit/receipt writes.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var json = AiJson.Write(records);
        await using var telemetry = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>()
            .UseNpgsql(db.Database.GetConnectionString(), options => options.CommandTimeout(2)).Options);
        await telemetry.Set<AiTurn>().Where(t => t.Id == turn && t.Status == "Processing" &&
            telemetry.Set<AiConversation>().Any(c => c.Id == t.ConversationId && c.LeaseId == turn))
            .ExecuteUpdateAsync(update => update.SetProperty(t => t.Invocations, json), timeout.Token);
    }
    private static AiTurnDetails TurnDetails(AiTurn turn, bool interrupted = false)
    {
        var records = AiJson.Read<List<AiInvocation>>(turn.Invocations);
        var start = records.FirstOrDefault(i => i.Kind == "TurnStart"); var end = records.LastOrDefault(i => i.Kind == "Turn");
        var resolved = records.LastOrDefault(i => i.Kind == "Interaction");
        var starts = records.Where(i => i.Kind == "HttpStart").ToArray();
        var attempts = starts.Select(i => records.LastOrDefault(f => f.Kind == "Http" && f.AttemptId == i.AttemptId) ?? i).ToArray();
        var usage = records.Where(i => i.Kind == (starts.Length > 0 ? "Http" : "Model")).ToArray();
        int? Sum(Func<AiInvocation, int?> field) => usage.Any(i => field(i).HasValue) ? usage.Sum(i => field(i) ?? 0) : null;
        var models = records.Count(i => i.Kind == "ModelStart");
        if (models == 0) models = records.Count(i => i.Kind == "Model");
        var toolCount = records.Count(i => i.Kind == "ToolStart");
        if (toolCount == 0) toolCount = records.Count(i => i.Kind == "Tool");
        return new(turn.Id, start?.Source ?? "Legacy", start?.ActionId, start?.ParentTurnId, models, starts.Length,
            starts.Count(i => i.AttemptOrdinal > 1), toolCount,
            resolved?.Code ?? end?.Code ?? turn.ErrorCode ?? (interrupted ? "Interrupted" : turn.Status),
            Sum(i => i.InputTokens), Sum(i => i.OutputTokens), end?.RetryAfterSeconds,
            attempts.Select(i => new AiAttemptDetails(i.CallId!.Value, i.CallOrdinal!.Value, i.AttemptId!.Value,
                i.AttemptOrdinal!.Value, i.StartedAt, i.HttpStatus, i.Outcome, i.Code, i.DurationMs, i.RetryAfterSeconds,
                i.InputTokens, i.OutputTokens, i.TotalTokens, i.ThoughtTokens, i.CachedTokens, i.OutputBytes, i.ProviderResponse)).ToArray(),
            records.Where(i => i.Kind is "Tool" or "ToolSkipped").Select(i => new AiToolDetails(i.Name, i.ToolOrdinal,
                i.Outcome, i.Code, i.DurationMs, i.ArgumentIssue, i.RoutingCalls, i.MatrixCalls)).ToArray(),
            usage.Length > 0 && usage.All(i => i.InputTokens.HasValue && i.OutputTokens.HasValue),
            records.LastOrDefault(i => i.Kind == "Analysis")?.Name,
            records.LastOrDefault(i => i.Kind == "Analysis")?.Source,
            records.Any(i => i.Kind == "Recovery" && i.Name == "TransportAnalysis"));
    }
}
