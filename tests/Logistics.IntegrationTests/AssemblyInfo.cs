// PostgreSQL integration tests share one dedicated database and mutate its driver rows.
// Run collections in sequence so "all drivers" and cleanup observe stable data.
[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]
