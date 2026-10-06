using Logistics.Domain.ValueObjects;
using Logistics.Application.Geospatial;
using Logistics.Contracts.Geospatial;
using Logistics.Infrastructure.Geospatial;

namespace Logistics.ArchitectureTests;

public sealed class GeospatialArchitectureTests
{
    [Fact]
    public void DomainAndContracts_DoNotDependOnOuterImplementationLayers()
    {
        var domainReferences = typeof(GeoCoordinate).Assembly.GetReferencedAssemblies().Select(reference => reference.Name);
        Assert.DoesNotContain("Logistics.Contracts", domainReferences);
        Assert.DoesNotContain("Logistics.Application", domainReferences);
        Assert.DoesNotContain("Logistics.Infrastructure", domainReferences);
        Assert.DoesNotContain("NetTopologySuite", domainReferences);
        var contractReferences = typeof(CoordinateDto).Assembly.GetReferencedAssemblies().Select(reference => reference.Name);
        Assert.DoesNotContain("Logistics.Infrastructure", contractReferences);
        Assert.DoesNotContain("Logistics.Domain", contractReferences);
        Assert.Equal("Logistics.Application", typeof(IRoutingService).Assembly.GetName().Name);
        Assert.Equal("Logistics.Infrastructure", typeof(OsrmRoutingService).Assembly.GetName().Name);
    }
}
