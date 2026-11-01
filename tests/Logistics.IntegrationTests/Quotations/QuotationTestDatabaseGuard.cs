using System.Text.RegularExpressions;
using Npgsql;

namespace Logistics.IntegrationTests.Quotations;

// Connection preflight for the forthcoming opt-in PostgreSQL fixture. Does not open a connection.
internal static partial class QuotationTestDatabaseGuard
{
    public static NpgsqlConnectionStringBuilder Validate(string? explicitlySuppliedConnection)
    {
        if (string.IsNullOrWhiteSpace(explicitlySuppliedConnection))
            throw new InvalidOperationException("Set LOGISTICS_LOG25_TEST_DATABASE explicitly; no application configuration fallback is allowed.");
        NpgsqlConnectionStringBuilder settings;
        try { settings = new(explicitlySuppliedConnection); }
        catch (ArgumentException)
        {
            // Do not retain a parser exception that may expose connection material.
            throw new InvalidOperationException("Invalid LOG-25 test connection configuration.");
        }
        if (!DedicatedName().IsMatch(settings.Database ?? string.Empty) || settings.Database == "test_log25_manual" || settings.Multiplexing
            || !string.IsNullOrWhiteSpace(settings.SearchPath))
            throw new InvalidOperationException("Use a dedicated automated test_log25_<suffix> database, never test_log25_manual, with multiplexing disabled and no search path override.");
        return settings;
    }

    public static void VerifyConnectedDatabase(string expected, string? actual)
    {
        if (!DedicatedName().IsMatch(expected) || expected == "test_log25_manual" || !string.Equals(expected, actual, StringComparison.Ordinal))
            throw new InvalidOperationException("LOG-25 test database identity mismatch; refuse SQL execution.");
    }

    [GeneratedRegex("\\Atest_log25_[a-z0-9][a-z0-9_]*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex DedicatedName();
}
