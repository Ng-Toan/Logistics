using Xunit;

// Separate STA dispatchers still share desktop focus and WPF popup activation.
// UI tests must not open competing windows in parallel.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
