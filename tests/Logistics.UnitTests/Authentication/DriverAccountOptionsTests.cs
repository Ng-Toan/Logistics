using Logistics.Infrastructure;
using Logistics.Infrastructure.Drivers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Logistics.UnitTests.Authentication;

public sealed class DriverAccountOptionsTests
{
    [Fact]
    public void MergedInfrastructureKeepsScheduleReviewDriverAndRealtimeRegistrationsWithoutDuplicates()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=unused.invalid;Database=unused;Username=unused"
        }).Build();
        var services = new ServiceCollection().AddLogging().AddInfrastructure(configuration);
        var expected = new (Type Service, string Implementation)[]
        {
            (typeof(Logistics.Application.Abstractions.Schedules.IWorkScheduleReadService), "WorkScheduleReadService"),
            (typeof(Logistics.Application.Abstractions.Schedules.IWorkScheduleWriteService), "WorkScheduleWriteService"),
            (typeof(Logistics.Application.TransportRequests.ITransportRequestReadService), "TransportRequestReadService"),
            (typeof(Logistics.Application.TransportRequests.ITransportRequestReviewService), "TransportRequestReviewService"),
            (typeof(Logistics.Application.TransportRequests.ITransportRequestWriteService), "TransportRequestWriteService"),
            (typeof(Logistics.Application.TransportRequests.IRequestLocationConfirmationService), "RequestLocationConfirmationService"),
            (typeof(Logistics.Application.Abstractions.Drivers.IDriverManagementService), "DriverManagementService"),
            (typeof(Logistics.Application.Realtime.IRealtimeTripService), "RealtimeTripService"),
            (typeof(Logistics.Application.Trips.IDirectAssignmentService), "DirectAssignmentService")
        };
        foreach (var (service, implementation) in expected)
        {
            var registration = Assert.Single(services, d => d.ServiceType == service);
            if (service == typeof(Logistics.Application.TransportRequests.ITransportRequestWriteService))
            {
                // LOG-36 aliases this interface and the coordinated writer to one scoped concrete writer.
                Assert.NotNull(registration.ImplementationFactory);
                var concrete = Assert.Single(services, d => d.ServiceType.Name == implementation);
                Assert.Equal(implementation, concrete.ImplementationType?.Name);
                Assert.Equal(ServiceLifetime.Scoped, concrete.Lifetime);
                Assert.NotNull(Assert.Single(services, d => d.ServiceType ==
                    typeof(Logistics.Application.TransportRequests.ICoordinatedDraftWriter)).ImplementationFactory);
            }
            else Assert.Equal(implementation, registration.ImplementationType?.Name);
            Assert.Equal(ServiceLifetime.Scoped, registration.Lifetime);
        }
    }

    [Theory]
    [InlineData(null, 24)]
    [InlineData("6", 6)]
    public void TemporaryPasswordHours_UsesDefaultOrConfiguredValue(string? configuredHours, int expected)
    {
        using var provider = BuildProvider(configuredHours);
        Assert.Equal(expected, provider.GetRequiredService<IOptions<DriverAccountOptions>>().Value.TemporaryPasswordHours);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public void TemporaryPasswordHours_RejectsNonPositiveValue(string configuredHours)
    {
        using var provider = BuildProvider(configuredHours);
        Assert.Throws<OptionsValidationException>(() =>
            provider.GetRequiredService<IOptions<DriverAccountOptions>>().Value);
    }

    private static ServiceProvider BuildProvider(string? configuredHours)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=unused.invalid;Database=unused;Username=unused"
        };
        if (configuredHours is not null)
            settings["DriverAccounts:TemporaryPasswordHours"] = configuredHours;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new ServiceCollection().AddLogging().AddInfrastructure(configuration).BuildServiceProvider();
    }
}
