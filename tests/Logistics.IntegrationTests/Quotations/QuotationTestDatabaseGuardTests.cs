namespace Logistics.IntegrationTests.Quotations;

public sealed class QuotationTestDatabaseGuardTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("Database=logistics")]
    [InlineData("Database=test_logistics_week1")]
    [InlineData("Database=test_log25_")]
    [InlineData("Database=test_log25_manual")]
    [InlineData("Database=test_log25_abc;Search Path=public,untrusted")]
    [InlineData("Database=test_log25_abc;Multiplexing=true")]
    [InlineData("Database=test_log25_abc;UnknownSetting=secret-value")]
    public void Unsafe_or_missing_configuration_is_rejected_without_disclosing_credentials(string? input)
    {
        var error = Assert.Throws<InvalidOperationException>(() => QuotationTestDatabaseGuard.Validate(input));
        Assert.DoesNotContain("secret-value", error.ToString());
    }

    [Fact]
    public void Explicit_dedicated_database_is_allowed_but_identity_must_match()
    {
        var settings = QuotationTestDatabaseGuard.Validate("Host=localhost;Database=test_log25_round_01");
        QuotationTestDatabaseGuard.VerifyConnectedDatabase(settings.Database!, "test_log25_round_01");
        Assert.Throws<InvalidOperationException>(() =>
            QuotationTestDatabaseGuard.VerifyConnectedDatabase(settings.Database!, "logistics"));
        Assert.Throws<InvalidOperationException>(() =>
            QuotationTestDatabaseGuard.VerifyConnectedDatabase("logistics", "logistics"));
        Assert.Throws<InvalidOperationException>(() =>
            QuotationTestDatabaseGuard.VerifyConnectedDatabase("test_log25_manual", "test_log25_manual"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("test_log25_other")]
    [InlineData("TEST_LOG25_ABC")]
    public void Connected_identity_mismatch_is_always_rejected(string? actual)
    {
        Assert.Throws<InvalidOperationException>(() =>
            QuotationTestDatabaseGuard.VerifyConnectedDatabase("test_log25_abc", actual));
    }
}
