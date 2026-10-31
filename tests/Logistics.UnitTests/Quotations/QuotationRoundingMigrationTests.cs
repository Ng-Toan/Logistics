using System.Text.RegularExpressions;
namespace Logistics.UnitTests.Quotations;
public sealed class QuotationRoundingMigrationTests
{
    [Fact]
    public void Approved_migration_installs_final_whole_vnd_checks_and_leaves_transaction_to_runner()
    {
        var sql = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schema", "20261029_120001_LOG-25_manual_quotation_and_contracts.sql"));
        // Inspect the money delta, not unrelated outbox FK references in the same file.
        sql = sql.Split("-- 2. BAO GIA:")[1].Split("-- 3. OUTBOX")[0];
        Assert.DoesNotMatch(new Regex(@"^\s*(BEGIN|COMMIT)\s*;", RegexOptions.Multiline | RegexOptions.IgnoreCase), sql);
        Assert.Contains("DROP CONSTRAINT ck_quote_charge_amount", sql);
        Assert.Contains("CHECK (amount = round(quantity * unit_price, 0))", sql);
        Assert.Contains("ck_quote_whole_vnd", sql);
        Assert.Contains("ck_quotation_whole_vnd", sql);
        Assert.Contains("expected original exact amount CHECK", sql);
        Assert.Contains("Legacy quotation money requires review", sql);
        Assert.DoesNotContain("round((quantity * unit_price), 2)", sql);
        Assert.DoesNotMatch(new Regex(@"^\s*(UPDATE|DELETE|INSERT)\s", RegexOptions.Multiline | RegexOptions.IgnoreCase), sql);
        Assert.DoesNotContain("email_delivery_logs", sql);
        Assert.DoesNotContain("customer_email_verification_tokens", sql);
    }
}
