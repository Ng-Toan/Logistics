using Logistics.Infrastructure;
using Logistics.Infrastructure.Drivers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Logistics.UnitTests.Authentication;

public sealed class DriverAccountOptionsTests
{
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
