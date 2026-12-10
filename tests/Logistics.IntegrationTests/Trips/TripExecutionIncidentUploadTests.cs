using System.Data.Common;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Contracts;
using Logistics.Contracts.Incidents;
using Logistics.Domain.Entities;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Incidents;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Trips;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;

namespace Logistics.IntegrationTests.Trips;

public sealed partial class TripExecutionPostgreSqlTests
{
    private sealed class IncidentStorage : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "log35-upload-" + Guid.NewGuid().ToString("N"));
        public IncidentStorage() => Directory.CreateDirectory(Root);
        public ExecutionFileStore Store(IContractEvidenceContentInspector? inspector = null) =>
            new(Options.Create(new ExecutionStorageOptions { RootPath = Root }), inspector ?? new ContractEvidenceInspector());
        public void Dispose()
        {
            var path = Path.GetFullPath(Root);
            if (!path.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
                || !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(path), @"\Alog35-upload-[a-f0-9]{32}\z"))
                throw new InvalidOperationException("Refusing unsafe test-storage cleanup.");
            Directory.Delete(path, true);
        }
    }

    private static byte[] IncidentPng(int variant = 0, int length = 0)
    {
        using var bitmap = new SkiaSharp.SKBitmap(2, 2);
        bitmap.Erase(new SkiaSharp.SKColor((uint)(0xff000000 | variant)));
        using var image = SkiaSharp.SKImage.FromBitmap(bitmap);
        using var png = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        var bytes = png.ToArray();
        // Valid decoded PNG with padding, to exercise actual upload byte limits.
        if (length > bytes.Length) Array.Resize(ref bytes, length);
        return bytes;
    }

    private static async Task<IncidentResponse> UploadReport(ReturnSourceFixture f, ExecutionFileStore store)
    {
        var trip = await f.AssignAsync(f.Day.AddHours(2));
        f.Clock.Now = f.Day.AddHours(2);
        await f.CommandAsync(trip, "start");
        return await new IncidentService(f.Db, f.Clock, store).CreateAsync(f.DriverAccount,
            new(trip, null, "OTHER", "Upload fixture", "UNKNOWN", null, Guid.NewGuid()), default);
    }

    private static LogisticsDbContext UploadDb(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(Connection).AddInterceptors(interceptors).Options);

    [Log31Fact]
    public async Task IncidentSequentialAndConcurrentPhotoRetriesKeepOneAttachmentAndFile()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        using var storage = new IncidentStorage();
        var report = await UploadReport(f, storage.Store());
        var bytes = IncidentPng();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivals = 0;
        async Task<IncidentAttachmentResponse> Upload(bool wait)
        {
            await using var db = UploadDb();
            if (wait)
            {
                if (Interlocked.Increment(ref arrivals) == 2) ready.SetResult();
                await ready.Task;
            }
            return await new IncidentService(db, f.Clock, storage.Store()).UploadAsync(f.DriverAccount, report.Id,
                "image.png", "image/png", bytes, default);
        }
        var results = await Task.WhenAll(Upload(true), Upload(true));
        Assert.Equal(results[0].Id, results[1].Id);
        Assert.Equal(results[0].Id, (await Upload(false)).Id);
        await using var verify = UploadDb();
        var attachment = Assert.Single(await verify.Attachments.ToListAsync());
        Assert.Equal(attachment.StoragePath, Path.GetFileName(Assert.Single(Directory.GetFiles(storage.Root))));
        Assert.Equal(bytes, (await new IncidentService(verify, f.Clock, storage.Store())
            .DownloadAsync(f.Admin, report.Id, attachment.Id, default)).Bytes);
        Assert.Equal(report.RowVersion + 1, await verify.Incidents.Where(i => i.Id == report.Id).Select(i => i.RowVersion).SingleAsync());
        Assert.Equal(1, await verify.AuditLogs.CountAsync(a => a.EntityId == report.Id && a.Action == "INCIDENT_ATTACHMENT_ADDED"));
    }

    [Log31Fact]
    public async Task IncidentPhotoCountLimitDoesNotWriteAnEleventhFile()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        using var storage = new IncidentStorage();
        var report = await UploadReport(f, storage.Store());
        var service = new IncidentService(f.Db, f.Clock, storage.Store());
        for (var i = 0; i < 10; i++)
            await service.UploadAsync(f.DriverAccount, report.Id, "image.png", "image/png", IncidentPng(i), default);
        var paths = Directory.GetFiles(storage.Root).Order().ToArray();
        await Assert.ThrowsAsync<BadRequestException>(() => service.UploadAsync(f.DriverAccount, report.Id,
            "image.png", "image/png", IncidentPng(10), default));
        Assert.Equal(paths, Directory.GetFiles(storage.Root).Order());
        Assert.Equal(10L, await f.Id("SELECT count(*) FROM attachments"));
        // Duplicate retries remain valid even at capacity and never remove the old file.
        await service.UploadAsync(f.DriverAccount, report.Id, "image.png", "image/png", IncidentPng(), default);
        Assert.Equal(paths, Directory.GetFiles(storage.Root).Order());
    }

    [Log31Fact]
    public async Task IncidentPhotoByteLimitDoesNotWriteAnotherFile()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        using var storage = new IncidentStorage();
        var report = await UploadReport(f, storage.Store());
        var service = new IncidentService(f.Db, f.Clock, storage.Store());
        for (var i = 0; i < 2; i++)
            await service.UploadAsync(f.DriverAccount, report.Id, "image.png", "image/png", IncidentPng(i, 5_000_000), default);
        var paths = Directory.GetFiles(storage.Root).Order().ToArray();
        await Assert.ThrowsAsync<BadRequestException>(() => service.UploadAsync(f.DriverAccount, report.Id,
            "image.png", "image/png", IncidentPng(2), default));
        Assert.Equal(paths, Directory.GetFiles(storage.Root).Order());
        Assert.Equal(2L, await f.Id("SELECT count(*) FROM attachments"));
        Assert.Equal(10_000_000L, await f.Id("SELECT sum(file_size_bytes) FROM attachments"));
    }

    private sealed class AfterValidation(Func<Task> action) : IContractEvidenceContentInspector
    {
        public async Task<bool> IsValidAsync(ReadOnlyMemory<byte> bytes, ContractEvidenceFormat format, CancellationToken ct)
        {
            var valid = await new ContractEvidenceInspector().IsValidAsync(bytes, format, ct);
            await action();
            return valid;
        }
    }

    [Log31Fact]
    public async Task IncidentPhotoRechecksClosureAndPermissionBeforeWritingEvenForDuplicates()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        using var storage = new IncidentStorage();
        var report = await UploadReport(f, storage.Store());
        var service = new IncidentService(f.Db, f.Clock, storage.Store());
        var bytes = IncidentPng();
        var file = await service.UploadAsync(f.DriverAccount, report.Id, "image.png", "image/png", bytes, default);
        var paths = Directory.GetFiles(storage.Root);
        await using (var db = UploadDb())
        {
            var racing = new IncidentService(db, f.Clock, storage.Store(new AfterValidation(async () =>
            {
                var current = await service.GetAsync(f.Admin, report.Id, default);
                var accepted = await service.AcceptAsync(f.Admin, report.Id, new(current.RowVersion, null), default);
                await service.ResolveAsync(f.Admin, report.Id, new(accepted.RowVersion, "Resolved"), default);
            })));
            await Assert.ThrowsAsync<ConflictException>(() => racing.UploadAsync(f.DriverAccount, report.Id, "image.png", "image/png", bytes, default));
        }
        await Assert.ThrowsAsync<ConflictException>(() => service.UploadAsync(f.DriverAccount, report.Id,
            "image.png", "image/png", IncidentPng(1), default));
        Assert.Equal(paths, Directory.GetFiles(storage.Root));
        Assert.Equal(1L, await f.Id("SELECT count(*) FROM attachments"));
        Assert.Equal(bytes, (await service.DownloadAsync(f.Admin, report.Id, file.Id, default)).Bytes);
    }

    [Log31Fact]
    public async Task IncidentPhotoRechecksChangedActorBeforeWriting()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        using var storage = new IncidentStorage();
        var report = await UploadReport(f, storage.Store());
        await using var db = UploadDb();
        var service = new IncidentService(db, f.Clock, storage.Store(new AfterValidation(() =>
            f.Sql($"UPDATE accounts SET status='LOCKED' WHERE account_id={f.DriverAccount}"))));
        await Assert.ThrowsAsync<ForbiddenException>(() => service.UploadAsync(f.DriverAccount, report.Id,
            "image.png", "image/png", IncidentPng(), default));
        Assert.Empty(Directory.GetFiles(storage.Root));
        Assert.Equal(0L, await f.Id("SELECT count(*) FROM attachments"));
    }

    private sealed class UploadFailure(string root, bool cancel) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            Assert.Equal(2, Directory.GetFiles(root).Length); // Prior committed image plus this operation's file.
            if (cancel) throw new OperationCanceledException("Synthetic cancellation after file write", ct);
            throw new InvalidOperationException("Synthetic save failure after file write");
        }
    }

    [Log31Fact]
    public async Task IncidentFailedOrCancelledSaveCleansOnlyItsOwnFileAndRollsBackDatabase()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        using var storage = new IncidentStorage();
        var report = await UploadReport(f, storage.Store());
        var service = new IncidentService(f.Db, f.Clock, storage.Store());
        var first = await service.UploadAsync(f.DriverAccount, report.Id, "image.png", "image/png", IncidentPng(), default);
        var paths = Directory.GetFiles(storage.Root);
        var version = (await service.GetAsync(f.Admin, report.Id, default)).RowVersion;
        foreach (var cancel in new[] { false, true })
        {
            await using var db = UploadDb(new UploadFailure(storage.Root, cancel));
            var failing = new IncidentService(db, f.Clock, storage.Store());
            if (cancel) await Assert.ThrowsAsync<OperationCanceledException>(() => failing.UploadAsync(f.DriverAccount, report.Id,
                "image.png", "image/png", IncidentPng(1), default));
            else await Assert.ThrowsAsync<InvalidOperationException>(() => failing.UploadAsync(f.DriverAccount, report.Id,
                "image.png", "image/png", IncidentPng(1), default));
            Assert.Equal(paths, Directory.GetFiles(storage.Root));
            Assert.Equal(1L, await f.Id("SELECT count(*) FROM attachments"));
            Assert.Equal(version, (await service.GetAsync(f.Admin, report.Id, default)).RowVersion);
            Assert.Equal(1L, await f.Id("SELECT count(*) FROM audit_logs WHERE action='INCIDENT_ATTACHMENT_ADDED'"));
        }
        Assert.Equal(first.Id, (await service.UploadAsync(f.DriverAccount, report.Id, "image.png", "image/png", IncidentPng(), default)).Id);
        Assert.Equal(paths, Directory.GetFiles(storage.Root));
        Assert.Equal(IncidentPng(), (await service.DownloadAsync(f.Admin, report.Id, first.Id, default)).Bytes);
    }

    private sealed class LostCommitAcknowledgement : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData data, CancellationToken ct = default)
            => throw new IOException("Synthetic lost commit acknowledgement");
    }

    [Log31Fact]
    public async Task IncidentUnknownCommitOutcomeKeepsCommittedImageAndRetryDoesNotDeleteIt()
    {
        await using var f = await ReturnSourceFixture.CreateAsync();
        using var storage = new IncidentStorage();
        var report = await UploadReport(f, storage.Store());
        await using (var db = UploadDb(new LostCommitAcknowledgement()))
            await Assert.ThrowsAsync<IOException>(() => new IncidentService(db, f.Clock, storage.Store())
                .UploadAsync(f.DriverAccount, report.Id, "image.png", "image/png", IncidentPng(), default));
        await using var verify = UploadDb();
        var attachment = Assert.Single(await verify.Attachments.ToListAsync());
        var path = Assert.Single(Directory.GetFiles(storage.Root));
        Assert.Equal(attachment.StoragePath, Path.GetFileName(path));
        var service = new IncidentService(verify, f.Clock, storage.Store());
        Assert.Equal(attachment.Id, (await service.UploadAsync(f.DriverAccount, report.Id, "image.png", "image/png", IncidentPng(), default)).Id);
        Assert.Equal(path, Assert.Single(Directory.GetFiles(storage.Root)));
        Assert.Equal(IncidentPng(), (await service.DownloadAsync(f.Admin, report.Id, attachment.Id, default)).Bytes);
        Assert.Equal(1, await verify.Attachments.CountAsync());
        Assert.Equal(1, await verify.AuditLogs.CountAsync(a => a.Action == "INCIDENT_ATTACHMENT_ADDED"));
    }
}
