using Logistics.Api.Quotations;
using Logistics.Application.Abstractions.Email;
using Logistics.Application.Quotations;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Quotations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Logistics.IntegrationTests.Quotations;

public sealed class QuotationWorkerReadinessTests
{
    private sealed class Protection(TaskCompletionSource observed) : IQuotationPayloadProtector
    {
        private int calls;
        public void EnsureReady()
        {
            if (Interlocked.Increment(ref calls) >= 2) observed.TrySetResult();
            throw new QuotationDeliveryUnavailableException("SYNTHETIC_SECRET_MUST_NOT_BE_LOGGED");
        }
        public string Protect(string value) => throw new InvalidOperationException();
        public string Unprotect(string value) => throw new InvalidOperationException();
    }
    private sealed class NoMail : IEmailSender
    {
        public int Calls;
        public Task SendAsync(string recipient, string subject, string html, CancellationToken ct = default)
        { Calls++; throw new InvalidOperationException(); }
    }
    private sealed class CaptureLogger : ILogger<QuotationOutboxWorker>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        { lock (Messages) Messages.Add(format(state, error)); }
    }
    [Fact]
    public async Task Repeated_configuration_failure_does_not_log_each_poll_or_connect_or_send()
    {
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var protection = new Protection(observed); var sender = new NoMail(); var log = new CaptureLogger();
        var options = Options.Create(new QuotationDeliveryOptions
        { Enabled = true, PublicBaseUrl = "https://example.invalid", KeyRingPath = "synthetic", PollSeconds = 1 });
        var contexts = new List<LogisticsDbContext>();
        var services = new ServiceCollection();
        services.AddScoped(_ =>
        {
            var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>()
                .UseNpgsql("Host=unused.invalid;Database=never_connect;Username=unused").Options);
            lock (contexts) contexts.Add(db);
            return new QuotationOutboxProcessor(db, protection, sender, options, TimeProvider.System);
        });
        using var provider = services.BuildServiceProvider();
        using var worker = new QuotationOutboxWorker(provider.GetRequiredService<IServiceScopeFactory>(), options, log);
        await worker.StartAsync(default);
        try { await observed.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { await worker.StopAsync(default); }
        Assert.Single(log.Messages);
        Assert.DoesNotContain("SYNTHETIC_SECRET", string.Join(" ", log.Messages));
        Assert.Equal(0, sender.Calls);
        foreach (var context in contexts) await context.DisposeAsync();
    }
}
