namespace Logistics.IntegrationTests.Support;

// AllDrivers writes and account/driver cleanup need a stable shared PostgreSQL dataset.
// Keep the database collections sequential while allowing independent API fakes in parallel.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PostgreSqlCollection
{
    public const string Name = "Shared PostgreSQL";
}
