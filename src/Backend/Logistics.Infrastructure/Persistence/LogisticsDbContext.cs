using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Persistence;

public sealed class LogisticsDbContext
    : DbContext
{
    public LogisticsDbContext(
        DbContextOptions<LogisticsDbContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(
        ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.ApplyConfigurationsFromAssembly(
            typeof(LogisticsDbContext).Assembly);
    }
}