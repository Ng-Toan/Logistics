using System.Data.Common;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Settings;
using Logistics.Contracts.Settings;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Logistics.Infrastructure.Settings;

public sealed class SystemSettingsService(LogisticsDbContext db, IMemoryCache cache, TimeProvider clock,
    ILogger<SystemSettingsService> logger) : ISystemSettingsReader
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string CacheKey = "LOG42:SystemSettings";
    private static SystemSettingsData Decode(string payload) {
        var v = JsonSerializer.Deserialize<SystemSettingsData>(payload, Json) ?? throw new JsonException("Missing settings.");
        // Older saved emails can still be read and corrected; every new save uses the strict rule.
        return SystemSettingsValidation.Validate(v, allowLegacyShortEmail:true).Count == 0 ? v : throw new JsonException("Invalid stored settings.");
    }
    public async Task<SystemSettingsResponse> ReadForAdminAsync(CancellationToken ct) {
        var row = await db.SystemSettings.AsNoTracking().SingleAsync(x => x.Id == 1, ct);
        return new(Decode(row.Payload),row.Version,row.UpdatedAt);
    }
    public async Task<SystemSettingsData> ReadAsync(CancellationToken ct = default) {
        if (cache.TryGetValue(CacheKey,out string? payload) && payload is not null) return Decode(payload);
        try {
            var row = await ReadForAdminAsync(ct);
            cache.Set(CacheKey,JsonSerializer.Serialize(row.Values,Json),TimeSpan.FromSeconds(30));
            return row.Values;
        } catch (Exception e) when (e is DbException or JsonException or InvalidOperationException) {
            // Do not cache failures; temporary database faults must not poison the reader.
            logger.LogWarning("System settings unavailable ({ErrorType}); using safe defaults.",e.GetType().Name);
            return new();
        }
    }
    public async Task<SystemSettingsResponse> UpdateAsync(UpdateSystemSettingsRequest input,long actor,CancellationToken ct) {
        var value = SettingsContentValidation.Validate(input.Values);
        var row = await db.SystemSettings.SingleAsync(x => x.Id == 1,ct);
        var persistedVersion = await db.SystemSettings.AsNoTracking().Where(x => x.Id == 1).Select(x => x.Version).SingleAsync(ct);
        if (input.Version != row.Version || input.Version != persistedVersion) throw new ConflictException("Cấu hình đã được người khác thay đổi. Hãy tải lại trước khi lưu.");
        var old = Decode(row.Payload);
        var changed = typeof(SystemSettingsData).GetProperties().Where(p =>
            JsonSerializer.Serialize(p.GetValue(old),Json) != JsonSerializer.Serialize(p.GetValue(value),Json)).Select(p => p.Name).ToArray();
        if (changed.Length == 0) return new(old,row.Version,row.UpdatedAt);
        row.Payload = JsonSerializer.Serialize(value,Json); row.Version = checked(row.Version+1); row.UpdatedAt = clock.GetUtcNow();
        db.AuditLogs.Add(new() { ActorAccountId=actor, ActorType=AuditActorType.Admin, EntityType="SYSTEM_SETTINGS", EntityId=1,
            Action="UPDATE_SYSTEM_SETTINGS", Description="Cập nhật cấu hình hệ thống", CreatedAt=clock.GetUtcNow(),
            Metadata=JsonSerializer.SerializeToDocument(new { fields=changed, fromVersion=input.Version, toVersion=row.Version }) });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw new ConflictException("Cấu hình đã thay đổi. Hãy tải lại trước khi lưu."); }
        cache.Remove(CacheKey); // Next read reloads committed values; other instances refresh within 30 seconds.
        return new(value,row.Version,row.UpdatedAt);
    }
}
