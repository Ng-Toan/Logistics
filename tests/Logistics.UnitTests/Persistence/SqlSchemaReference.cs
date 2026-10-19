using System.Text.RegularExpressions;

namespace Logistics.UnitTests.Persistence;

internal sealed class SqlSchemaReference
{
    internal sealed record Column(string Type, bool Nullable, string? DefaultSql);
    internal sealed record ForeignKey(string Name, string[] Columns, string Principal, string[] PrincipalColumns, string DeleteRule);
    internal sealed record Index(string Name, string[] Columns, bool Unique, string? Filter, bool[] Descending);
    internal sealed class Table
    {
        public Dictionary<string, Column> Columns { get; } = [];
        public Dictionary<string, string> Checks { get; } = [];
        public string[] PrimaryKey { get; set; } = [];
        public List<string[]> UniqueKeys { get; } = [];
        public List<ForeignKey> ForeignKeys { get; } = [];
        public List<Index> Indexes { get; } = [];
        public HashSet<string> IdentityColumns { get; } = [];
        public bool UpdatesTimestamp { get; set; }
    }

    public Dictionary<string, Table> Tables { get; } = [];

    public static SqlSchemaReference Load()
    {
        var sql = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schema", "logistics_schema_reference.sql"));
        var result = new SqlSchemaReference();
        foreach (Match match in Regex.Matches(sql, @"CREATE TABLE public\.(\w+) \((.*?)\r?\n\);", RegexOptions.Singleline))
        {
            var table = new Table();
            foreach (var item in SplitExpressions(match.Groups[2].Value))
            {
                var check = Regex.Match(item, @"^CONSTRAINT (\w+) CHECK \((.*)\)$", RegexOptions.Singleline);
                if (check.Success)
                {
                    table.Checks.Add(check.Groups[1].Value, NormalizeWhitespace(check.Groups[2].Value));
                    continue;
                }
                var column = Regex.Match(item, @"^(\w+) (.+)$", RegexOptions.Singleline);
                var definition = NormalizeWhitespace(column.Groups[2].Value);
                var type = Regex.Split(definition, @" DEFAULT | CONSTRAINT | NOT NULL")[0];
                var defaultValue = Regex.Match(definition, @" DEFAULT (.*?)(?: CONSTRAINT | NOT NULL|$)");
                table.Columns.Add(column.Groups[1].Value, new Column(type, !definition.Contains("NOT NULL"), defaultValue.Success ? defaultValue.Groups[1].Value : null));
            }
            result.Tables.Add(match.Groups[1].Value, table);
        }
        foreach (Match match in Regex.Matches(sql, @"ALTER TABLE ONLY public\.(\w+)\s+ADD CONSTRAINT (\w+) (PRIMARY KEY|UNIQUE) \((.*?)\);", RegexOptions.Singleline))
        {
            var table = result.Tables[match.Groups[1].Value];
            var columns = SplitExpressions(match.Groups[4].Value);
            if (match.Groups[3].Value == "PRIMARY KEY") table.PrimaryKey = columns;
            else
            {
                table.UniqueKeys.Add(columns);
                table.Indexes.Add(new Index(match.Groups[2].Value, columns, true, null, new bool[columns.Length]));
            }
        }
        foreach (Match match in Regex.Matches(sql, @"CREATE (UNIQUE )?INDEX (\w+) ON public\.(\w+) USING \w+ \((.*?)\)(?: WHERE (.*?))?;", RegexOptions.Singleline))
        {
            var columns = SplitExpressions(match.Groups[4].Value);
            // lower(...) expression indexes are maintained by SQL, not EF property indexes.
            if (columns.Any(column => column.Contains('('))) continue;
            result.Tables[match.Groups[3].Value].Indexes.Add(new Index(match.Groups[2].Value,
                columns.Select(column => column.Split(' ')[0]).ToArray(), match.Groups[1].Success,
                match.Groups[5].Success ? match.Groups[5].Value : null, columns.Select(column => column.EndsWith(" DESC")).ToArray()));
        }
        foreach (Match match in Regex.Matches(sql, @"ALTER TABLE ONLY public\.(\w+)\s+ADD CONSTRAINT (\w+) FOREIGN KEY \((.*?)\) REFERENCES public\.(\w+)\((.*?)\) ON DELETE (RESTRICT|SET NULL);", RegexOptions.Singleline))
        {
            result.Tables[match.Groups[1].Value].ForeignKeys.Add(new ForeignKey(match.Groups[2].Value,
                SplitExpressions(match.Groups[3].Value), match.Groups[4].Value, SplitExpressions(match.Groups[5].Value), match.Groups[6].Value));
        }
        foreach (Match match in Regex.Matches(sql, @"ALTER TABLE public\.(\w+) ALTER COLUMN (\w+) ADD GENERATED ALWAYS AS IDENTITY"))
            result.Tables[match.Groups[1].Value].IdentityColumns.Add(match.Groups[2].Value);
        foreach (Match match in Regex.Matches(sql, @"CREATE TRIGGER \w+ BEFORE UPDATE ON public\.(\w+) FOR EACH ROW EXECUTE FUNCTION public\.set_updated_at_and_version\(\);"))
            result.Tables[match.Groups[1].Value].UpdatesTimestamp = true;
        // The authoritative base SQL stays unchanged; verify the explicit LOG-21 extension too.
        var migration = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schema", "LOG-21_request_stop_location_confirmation.sql"));
        foreach (Match addition in Regex.Matches(migration,
                     @"ALTER TABLE public\.(\w+)\s+ADD COLUMN (\w+) (timestamp with time zone);"))
            result.Tables[addition.Groups[1].Value].Columns.Add(addition.Groups[2].Value,
                new Column(addition.Groups[3].Value, true, null));
        var review = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schema", "20261018_request_review_soft_delete.sql"));
        var upgrade = Regex.Match(review, @"ALTER TABLE public\.transport_requests\s+(ADD COLUMN .*?);", RegexOptions.Singleline);
        foreach (var rawClause in SplitExpressions(upgrade.Groups[1].Value))
        {
            var clause = NormalizeWhitespace(rawClause);
            var addedColumn = Regex.Match(clause, @"^ADD COLUMN (\w+) (bigint|timestamptz|text) NULL$");
            if (addedColumn.Success)
            {
                result.Tables["transport_requests"].Columns.Add(addedColumn.Groups[1].Value,
                    new Column(addedColumn.Groups[2].Value, true, null));
                continue;
            }
            var fk = Regex.Match(clause, @"^ADD CONSTRAINT (\w+) FOREIGN KEY \((\w+)\) REFERENCES public\.accounts\(account_id\) ON DELETE RESTRICT$", RegexOptions.Singleline);
            if (fk.Success)
            {
                result.Tables["transport_requests"].ForeignKeys.Add(new ForeignKey(fk.Groups[1].Value,
                    [fk.Groups[2].Value], "accounts", ["account_id"], "RESTRICT"));
                continue;
            }
            var checkUpgrade = Regex.Match(clause, @"^ADD CONSTRAINT (\w+) CHECK \((.*)\)$", RegexOptions.Singleline);
            if (checkUpgrade.Success)
                result.Tables["transport_requests"].Checks.Add(checkUpgrade.Groups[1].Value,
                    NormalizeWhitespace(checkUpgrade.Groups[2].Value));
            else throw new InvalidOperationException("Unrecognized review migration clause.");
        }
        var weeklyMigration = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schema", "20261017_log23_weekly_schedule.sql"));
        foreach (Match addition in Regex.Matches(weeklyMigration,
                     @"ALTER TABLE public\.(\w+)\s+ADD CONSTRAINT (\w+)\s+CHECK \((.*?)\);", RegexOptions.Singleline))
            result.Tables[addition.Groups[1].Value].Checks.Add(addition.Groups[2].Value,
                NormalizeWhitespace(addition.Groups[3].Value));
        foreach (Match addition in Regex.Matches(weeklyMigration,
                     @"CREATE UNIQUE INDEX (\w+)\s+ON public\.(\w+) \((.*?)\);", RegexOptions.Singleline))
        {
            var columns = SplitExpressions(addition.Groups[3].Value);
            result.Tables[addition.Groups[2].Value].Indexes.Add(new Index(addition.Groups[1].Value,
                columns, true, null, new bool[columns.Length]));
        }
        return result;
    }

    private static string[] SplitExpressions(string input)
    {
        List<string> parts = [];
        var start = 0;
        var depth = 0;
        var quoted = false;
        for (var index = 0; index < input.Length; index++)
        {
            var character = input[index];
            if (character == '\'')
            {
                if (quoted && index + 1 < input.Length && input[index + 1] == '\'') { index++; continue; }
                quoted = !quoted;
            }
            else if (!quoted)
            {
                if (character == '(') depth++;
                else if (character == ')') depth--;
                else if (character == ',' && depth == 0) { parts.Add(input[start..index].Trim()); start = index + 1; }
            }
        }
        parts.Add(input[start..].Trim());
        return parts.ToArray();
    }

    public static string NormalizeWhitespace(string input) => Regex.Replace(input, @"\s+", " ");
    public static string NormalizeType(string input) => input.Replace("character varying", "varchar").Replace("timestamp with time zone", "timestamptz")
        .Replace("timestamp without time zone", "timestamp").Replace("time without time zone", "time").Replace(" ", "");
    public static string? NormalizeDefault(string? input) => input is null ? null : Regex.Replace(input, @"::(?:character varying|numeric|bigint|integer|text|boolean)", "");
}
