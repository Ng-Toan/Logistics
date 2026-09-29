using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Logistics.Application.Abstractions.Persistence;

namespace Logistics.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        string connectionString)
    {
        services.AddDbContext<LogisticsDbContext>(options =>
        {
            options.UseNpgsql(connectionString);
        });

        services
            .AddHealthChecks()
            .AddDbContextCheck<LogisticsDbContext>(
                name: "postgresql");

        services.AddScoped<IUnitOfWork, UnitOfWork>();

        return services;
    }
}