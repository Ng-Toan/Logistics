using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DbUp.Postgresql;

namespace Logistics.Infrastructure.Persistence.Migrations;

public sealed record MigrationScript(string Name, string Sql, string Sha256);

/// <summary>Discovers packaged migrations; the released legacy group stays fixed and separate.</summary>
public sealed class MigrationCatalog
{
    public const string LegacyName = "legacy-through-20261018";
    // Released and manually applied before integration with this runner. Keep its
    // identity and SQL immutable; this is not a second naming convention.
    public const string Log25Name = "20261029_120001_LOG-25_manual_quotation_and_contracts.sql";
    public const string Log25Sha256 = "27539112CAFAE6E0811C2B19C127AC7CC7E45AED79AFC959FBDB1879C870E940";
    // The same SQL was first journaled locally under KAN-58. Accept that exact
    // historical identity on read; new databases only journal the LOG_26 name.
    public const string Log26Name = "20261101_010000_LOG_26_deposit_payment.sql";
    public const string Log26HistoricalName = "20261101_010000_KAN-58_deposit_payment.sql";
    public const string Log26Sha256 = "68072424B3E9F2630F07978BCC6E0C29444E1B4AC0303727778AFB3BA136AEC6";
    public static readonly string[] LegacyFiles =
    [
        "logistics_schema_reference.sql",
        "20261006_log17_gps_realtime_outbox.sql",
        "20261006_log17_offer_realtime_outbox.sql",
        "LOG-20_customer_code_sequence.sql",
        "LOG-21_request_stop_location_confirmation.sql",
        "20261017_log23_weekly_schedule.sql",
        "20261018_request_review_soft_delete.sql"
    ];

    public IReadOnlyList<MigrationScript> Scripts { get; }
    public string ExpectedLegacySchemaHash { get; }

    public MigrationCatalog() : this(Load(ResourceNames(), Resource), Resource("LegacySchemaHash").Trim()) { }

    // Explicit catalogs also allow isolated provider tests without shipping synthetic SQL.
    public MigrationCatalog(IEnumerable<MigrationScript> scripts, string expectedLegacySchemaHash)
    {
        var supplied = scripts.ToArray();
        Scripts = supplied.Take(1).Concat(supplied.Skip(1).OrderBy(x => x.Name, StringComparer.Ordinal)).ToArray();
        ExpectedLegacySchemaHash = expectedLegacySchemaHash;
        if (Scripts.Count == 0 || Scripts[0].Name != LegacyName)
            throw new MigrationValidationException("Missing legacy migration group.");
        var duplicate = Scripts.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new MigrationValidationException($"Duplicate migration name (case-insensitive): {string.Join(", ", duplicate.Select(x => x.Name))}.");
        var timestamps = new HashSet<string>(StringComparer.Ordinal);
        foreach (var script in Scripts.Skip(1))
        {
            var releasedLog25 = script.Name == Log25Name;
            if (releasedLog25 && (Hash(script.Sql) != Log25Sha256 || script.Sha256 != Log25Sha256))
                throw new MigrationValidationException("Released LOG-25 SQL changed. Keep the original immutable and add a forward migration.");
            if (script.Name == Log26Name && (Hash(script.Sql) != Log26Sha256 || script.Sha256 != Log26Sha256))
                throw new MigrationValidationException("Applied LOG-26 SQL changed. Keep the original immutable and add a forward migration.");
            if ((!releasedLog25 && !Regex.IsMatch(script.Name, @"\A[0-9]{8}_[0-9]{6}_(?:LOG_[1-9][0-9]*|KAN-[1-9][0-9]*)_[a-z][a-z0-9]*(?:_[a-z0-9]+)*\.sql\z", RegexOptions.CultureInvariant)) ||
                !DateTime.TryParseExact(script.Name[..15], "yyyyMMdd_HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                string.CompareOrdinal(script.Name[..15], "20261022_000000") < 0)
                throw new MigrationValidationException($"Invalid migration filename: {script.Name}. Use yyyyMMdd_HHmmss_<Jira code>_<lowercase_description>.sql with a valid Vietnam local timestamp.");
            if (!timestamps.Add(script.Name[..15]))
                throw new MigrationValidationException($"Duplicate migration timestamp: {script.Name}.");
            try { ValidateTransactional(script.Sql); }
            catch (MigrationValidationException exception)
            { throw new MigrationValidationException($"Invalid migration {script.Name}: {exception.Message}"); }
        }
    }

    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(text))));
    public static bool IsHistoricalLog26Name(string journalName, MigrationScript script) =>
        journalName == Log26HistoricalName && script.Name == Log26Name && script.Sha256 == Log26Sha256;
    public static string Canonical(string text) => text.Replace("\r\n", "\n").Replace("\r", "\n");

    // Also usable with an isolated fixture assembly. Production only reads this binary's resources.
    public static MigrationCatalog Discover(IEnumerable<string> resourceNames, Func<string, string> readResource,
        string expectedLegacySchemaHash) => new(Load(resourceNames, readResource), expectedLegacySchemaHash);

    private static IEnumerable<string> ResourceNames() => typeof(MigrationCatalog).Assembly.GetManifestResourceNames();

    private static IEnumerable<MigrationScript> Load(IEnumerable<string> resourceNames, Func<string, string> readResource)
    {
        var resources = resourceNames
            .Where(n => n.StartsWith("MigrationSql.", StringComparison.Ordinal)).Select(n => n[13..]).ToArray();
        var duplicate = resources.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new MigrationValidationException($"Duplicate SQL resource name (case-insensitive): {string.Join(", ", duplicate)}.");
        foreach (var legacy in LegacyFiles)
            if (!resources.Contains(legacy, StringComparer.Ordinal))
                throw new MigrationValidationException($"Missing immutable legacy SQL resource: {legacy}.");
        var names = resources.Except(LegacyFiles, StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        var originals = LegacyFiles.Select(n => Canonical(readResource("MigrationSql." + n))).ToArray();
        var legacyHash = Hash(string.Join("\n", LegacyFiles.Zip(originals, (n, sql) => n + "\n" + Hash(sql))));
        if (legacyHash != "0E2A58D2216F2ECA70AF453062C94E3D754CC53C3C9A96EFD01F7553C543094C")
            throw new MigrationValidationException("Released legacy SQL changed. Keep originals immutable and add a forward migration.");
        var parser = new PostgresqlConnectionManager("Host=unused");
        var adapted = new List<string>();
        for (var i = 0; i < originals.Length; i++)
        {
            // The immutable pg_dump has two psql client-only directives. No other backslash command is allowed.
            var sql = i == 0 ? Regex.Replace(originals[i], @"(?m)^\\(?:un)?restrict [A-Za-z0-9]+\s*$", "") : originals[i];
            if (Regex.IsMatch(sql, @"(?m)^\\")) throw new MigrationValidationException("Unsupported psql directive.");
            var commands = parser.SplitScriptIntoCommands(sql).ToList();
            if (i > 0)
            {
                if (LeadingSql(commands[0]).TrimEnd(';') != "BEGIN" || LeadingSql(commands[^1]).TrimEnd(';') != "COMMIT")
                    throw new MigrationValidationException("Legacy transaction envelope changed; review the transition adapter.");
                commands.RemoveAt(commands.Count - 1);
                commands.RemoveAt(0);
            }
            adapted.Add(string.Join(";\n", commands) + ";");
            adapted.Add("SET search_path = public, pg_catalog;");
        }
        yield return new MigrationScript(LegacyName, string.Join("\n", adapted), legacyHash);
        foreach (var name in names)
        {
            var sql = Canonical(readResource("MigrationSql." + name));
            yield return new MigrationScript(name, sql, Hash(sql));
        }
    }

    private static string LeadingSql(string sql)
    {
        var position = 0;
        while (position < sql.Length)
        {
            if (char.IsWhiteSpace(sql[position])) { position++; continue; }
            if (sql.AsSpan(position).StartsWith("--"))
            {
                var end = sql.IndexOf('\n', position);
                position = end < 0 ? sql.Length : end + 1;
                continue;
            }
            if (sql.AsSpan(position).StartsWith("/*"))
            {
                var depth = 1;
                position += 2;
                while (depth > 0 && position < sql.Length)
                {
                    if (sql.AsSpan(position).StartsWith("/*")) { depth++; position += 2; }
                    else if (sql.AsSpan(position).StartsWith("*/")) { depth--; position += 2; }
                    else position++;
                }
                if (depth != 0) throw new MigrationValidationException("Unterminated SQL comment.");
                continue;
            }
            break;
        }
        return sql[position..].TrimEnd();
    }

    private static void ValidateTransactional(string sql)
    {
        if (Regex.IsMatch(sql, @"(?m)^\s*\\")) throw new MigrationValidationException("psql commands are not application migrations.");
        foreach (var command in new PostgresqlConnectionManager("Host=unused").SplitScriptIntoCommands(sql))
        {
            var leading = LeadingSql(command);
            if (Regex.IsMatch(leading, @"^(BEGIN|START\s+TRANSACTION|COMMIT|END|ROLLBACK|ABORT|SAVEPOINT|RELEASE|PREPARE\s+TRANSACTION|VACUUM|CREATE\s+DATABASE|ALTER\s+SYSTEM)\b", RegexOptions.IgnoreCase) ||
                Regex.IsMatch(leading, @"\bCONCURRENTLY\b", RegexOptions.IgnoreCase))
                throw new MigrationValidationException("Transaction control/nontransactional SQL requires a separately reviewed execution policy. Do not nest transactions.");
        }
    }

    internal static string Resource(string name)
    {
        using var stream = typeof(MigrationCatalog).Assembly.GetManifestResourceStream(name)
            ?? throw new MigrationValidationException("Missing migration resource.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
