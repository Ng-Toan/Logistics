using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Quotations;

public sealed partial class QuotationCommandRunner(LogisticsDbContext db, TimeProvider clock) : IQuotationCommandRunner
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static string PayloadHash(object input)
    {
        using var document = JsonSerializer.SerializeToDocument(input, input.GetType(), Json);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer)) { WriteCanonical(writer, document.RootElement, null); }
        return Convert.ToHexString(SHA256.HashData(buffer.ToArray()));
    }
    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value, string? name)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
            { writer.WritePropertyName(property.Name); WriteCanonical(writer, property.Value, property.Name); }
            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        { writer.WriteStartArray(); foreach (var item in value.EnumerateArray()) WriteCanonical(writer, item, null); writer.WriteEndArray(); }
        else if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
            writer.WriteRawValue(number.ToString("G29", System.Globalization.CultureInfo.InvariantCulture));
        else if (name is "validUntil" or "completedSigningAt" && value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var date))
            writer.WriteStringValue(date.ToUniversalTime());
        else value.WriteTo(writer);
    }

    public async Task<T> RunAsync<T>(long actor, string method, string path, string? key, object input,
        Func<long, Task<T>> execute, CancellationToken ct)
    {
        try { return await RunCore(actor, method, path, key, input, execute, ct); }
        catch (Exception e) when (IsConcurrencyFailure(e))
        { throw new ConflictException("Có command đồng thời; giữ cùng Idempotency-Key và kiểm tra kết quả trước khi thử lại."); }
        catch (DbUpdateConcurrencyException)
        { throw new ConflictException("Dữ liệu đã thay đổi; tải lại trước khi thao tác."); }
        catch (Npgsql.PostgresException e) when (e.SqlState.StartsWith("P1", StringComparison.Ordinal) || e.SqlState is "23505" or "23503" or "23514")
        { throw new ConflictException("Dữ liệu/trạng thái không còn đáp ứng ràng buộc LOG-25; tải lại và kiểm tra phiên bản."); }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException p && (p.SqlState.StartsWith("P1", StringComparison.Ordinal) || p.SqlState is "23505" or "23503" or "23514"))
        { throw new ConflictException("Dữ liệu/trạng thái không còn đáp ứng ràng buộc LOG-25; tải lại và kiểm tra phiên bản."); }
    }

    // EF's Npgsql execution strategy can wrap a transient PostgreSQL error in
    // InvalidOperationException, including on FromSql row-lock queries.
    internal static bool IsConcurrencyFailure(Exception error)
    {
        for(Exception? current=error;current is not null;current=current.InnerException)
            if(current is Npgsql.PostgresException {SqlState:"55P03" or "40P01" or "40001"})return true;
        return false;
    }

    private async Task<T> RunCore<T>(long actor, string method, string path, string? key, object input,
        Func<long, Task<T>> execute, CancellationToken ct)
    {
        if (actor <= 0) throw new UnauthorizedAccessException();
        if (key is null || !KeyFormat().IsMatch(key))
            throw new BadRequestException("Cần Idempotency-Key từ 8–150 ký tự ASCII chữ/số/gạch nối/gạch dưới.");
        var hash = PayloadHash(input);
        var lockBytes = SHA256.HashData(Encoding.UTF8.GetBytes($"LOG25:{actor}:{method}:{path}:{key}"));
        var lockId = System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(lockBytes);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout='5s'", ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({lockId})", ct);
        var verb = Enum.Parse<IdempotencyHttpMethod>(method, true);
        var old = await db.IdempotencyRequests.AsNoTracking().SingleOrDefaultAsync(r => r.AccountId == actor && r.HttpMethod == verb
            && r.RequestPath == path && r.IdempotencyKey == key, ct);
        if (old is not null)
        {
            var decision = QuotationIdempotencyRules.Evaluate(old.RequestHash, hash,
                old.ProcessingStatus is IdempotencyProcessingStatus.Completed or IdempotencyProcessingStatus.Failed,
                old.ExpiresAt, old.ResponseBody is not null, clock.GetUtcNow());
            if (decision == QuotationReplayDecision.Conflict) throw new ConflictException("Idempotency-Key đã được dùng với nội dung khác.");
            if (decision == QuotationReplayDecision.Processing) throw new ConflictException("Command đang xử lý hoặc cần đối soát; không tự thực thi lại.");
            if (decision == QuotationReplayDecision.Expired) throw new QuotationReplayExpiredException();
            if (old.ProcessingStatus == IdempotencyProcessingStatus.Failed)
                throw (old.ResponseBody!.RootElement.Deserialize<QuotationCommandFailure>(Json)
                    ?? throw new ConflictException("Không đọc được lỗi đã ghi; không được thực thi lại.")).Restore();
            return old.ResponseBody!.RootElement.Deserialize<T>(Json)
                ?? throw new ConflictException("Không đọc được kết quả đã ghi; command không được thực thi lại.");
        }
        var now = clock.GetUtcNow();
        var row = new IdempotencyRequest { AccountId = actor, HttpMethod = verb, RequestPath = path,
            IdempotencyKey = key, RequestHash = hash, CreatedAt = now, UpdatedAt = now,
            ExpiresAt = now.AddDays(30), ProcessingStatus = IdempotencyProcessingStatus.Processing };
        db.IdempotencyRequests.Add(row); await db.SaveChangesAsync(ct);
        await tx.CreateSavepointAsync("quotation_body", ct);
        T result;
        try { result = await execute(row.Id); }
        catch (Exception e) when (QuotationCommandFailure.From(e) is not null)
        {
            var failure = QuotationCommandFailure.From(e)!;
            await tx.RollbackToSavepointAsync("quotation_body", ct);
            db.ChangeTracker.Clear(); db.IdempotencyRequests.Attach(row);
            row.ProcessingStatus = IdempotencyProcessingStatus.Failed; row.ResponseStatusCode = failure.Status;
            row.ResponseBody = JsonSerializer.SerializeToDocument(failure, Json); row.CompletedAt = clock.GetUtcNow();
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
            throw;
        }
        row.ProcessingStatus = IdempotencyProcessingStatus.Completed;
        row.ResponseStatusCode = method == "POST" && path == "/api/quotations" ? 201 : 200;
        row.ResponseBody = JsonSerializer.SerializeToDocument(result, Json);
        row.CompletedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{8,150}\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyFormat();
}
