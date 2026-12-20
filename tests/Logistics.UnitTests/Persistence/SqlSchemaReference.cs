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
        var quotationMigration = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schema", "20261029_120001_LOG-25_manual_quotation_and_contracts.sql"));
        foreach (Match alteration in Regex.Matches(quotationMigration,
                     @"ALTER TABLE public\.(\w+) ALTER COLUMN (\w+) DROP NOT NULL;"))
        {
            var table = result.Tables[alteration.Groups[1].Value];
            var column = alteration.Groups[2].Value;
            table.Columns[column] = table.Columns[column] with { Nullable = true };
        }
        var roundingMigration = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schema", "20261029_120001_LOG-25_manual_quotation_and_contracts.sql"));
        var roundingCheck = Regex.Match(roundingMigration, @"ADD CONSTRAINT ck_quote_charge_amount CHECK \((.*?)\);", RegexOptions.Singleline);
        if (!roundingCheck.Success) throw new InvalidOperationException("Missing approved KAN-51 rounding CHECK.");
        result.Tables["quotation_charge_items"].Checks["ck_quote_charge_amount"] = NormalizeWhitespace(roundingCheck.Groups[1].Value);
        // Approved KAN-50 additive foundation (no base SQL edits).
        var versionSql = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schema", "20261029_120001_LOG-25_manual_quotation_and_contracts.sql"));
        if (!versionSql.Contains("DROP CONSTRAINT contracts_quotation_id_key")) throw new InvalidOperationException("Missing KAN-50 version delta.");
        result.Tables["contracts"].Indexes.RemoveAll(x => x.Name == "contracts_quotation_id_key");
        result.Tables["contracts"].UniqueKeys.RemoveAll(x => x.SequenceEqual(new[] { "quotation_id" }));
        result.Tables["contract_responses"].Columns.Add("recorded_by", new Column("bigint", true, null));
        result.Tables["contract_responses"].ForeignKeys.Add(new ForeignKey("fk_contract_response_recorded_by", ["recorded_by"], "accounts", ["account_id"], "RESTRICT"));
        foreach (var file in new[] { "20261029_120001_LOG-25_manual_quotation_and_contracts.sql" })
        {
            var delta = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"Schema",file));
            foreach(Match check in Regex.Matches(delta,@"ALTER TABLE public\.(\w+) ADD CONSTRAINT (\w+) CHECK \((.*?)\);",RegexOptions.Singleline))
                if(result.Tables.TryGetValue(check.Groups[1].Value,out var table)) table.Checks[check.Groups[2].Value]=NormalizeWhitespace(check.Groups[3].Value);
        }
        result.Tables["contracts"].Columns.Add("deposit_due_at",new Column("timestamptz",true,null));
        var routePricing = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schema", "20261213_170000_LOG_37_route_pricing.sql"));
        foreach (Match addition in Regex.Matches(routePricing, @"ALTER TABLE public\.(\w+) ADD COLUMN (\w+) (jsonb);"))
            result.Tables[addition.Groups[1].Value].Columns.Add(addition.Groups[2].Value, new Column(addition.Groups[3].Value, true, null));
        foreach (Match check in Regex.Matches(routePricing, @"ALTER TABLE public\.(\w+) ADD CONSTRAINT (\w+)\s+CHECK \((.*?)\);", RegexOptions.Singleline))
            result.Tables[check.Groups[1].Value].Checks[check.Groups[2].Value] = NormalizeWhitespace(check.Groups[3].Value);
        var depositSql = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schema", "20261101_010000_LOG_26_deposit_payment.sql"));
        var linkDefinition = Regex.Match(depositSql, @"CREATE TABLE public\.contract_deposit_links \((.*?)\r?\n\);", RegexOptions.Singleline);
        if (!linkDefinition.Success) throw new InvalidOperationException("Missing LOG-26 deposit link table.");
        var links = new Table();
        result.Tables.Add("contract_deposit_links", links);
        foreach (var item in SplitExpressions(linkDefinition.Groups[1].Value))
        {
            var check = Regex.Match(item, @"^CONSTRAINT (\w+) CHECK \((.*)\)$");
            if (check.Success)
            {
                links.Checks.Add(check.Groups[1].Value, check.Groups[2].Value);
                continue;
            }

            var column = Regex.Match(item, @"^(\w+) (\w+(?:\(\d+\))?)(.*)$");
            var name = column.Groups[1].Value;
            var attributes = column.Groups[3].Value;
            var defaultValue = Regex.Match(attributes, @" DEFAULT (.+)$");
            var primaryKey = attributes.Contains(" PRIMARY KEY");
            links.Columns.Add(name, new Column(column.Groups[2].Value,
                !primaryKey && !attributes.Contains(" NOT NULL"), defaultValue.Success ? defaultValue.Groups[1].Value : null));
            if (primaryKey) { links.PrimaryKey = [name]; links.UniqueKeys.Add([name]); }
            if (attributes.Contains(" UNIQUE"))
            {
                links.UniqueKeys.Add([name]);
                links.Indexes.Add(new Index($"contract_deposit_links_{name}_key", [name], true, null, [false]));
            }
            var foreignKey = Regex.Match(attributes, @"REFERENCES public\.(\w+)\((\w+)\) ON DELETE (RESTRICT|SET NULL)");
            if (foreignKey.Success)
                links.ForeignKeys.Add(new ForeignKey($"contract_deposit_links_{name}_fkey", [name],
                    foreignKey.Groups[1].Value, [foreignKey.Groups[2].Value], foreignKey.Groups[3].Value));
        }

        foreach (Match addition in Regex.Matches(depositSql, @"ALTER TABLE public\.(\w+) ADD COLUMN (\w+) ([^;]+);"))
            result.Tables[addition.Groups[1].Value].Columns.Add(addition.Groups[2].Value, new Column(addition.Groups[3].Value, true, null));
        foreach (Match check in Regex.Matches(depositSql, @"ALTER TABLE public\.(\w+) ADD CONSTRAINT (\w+)\s+CHECK\s*\((.*?)\);", RegexOptions.Singleline))
            result.Tables[check.Groups[1].Value].Checks[check.Groups[2].Value] = NormalizeWhitespace(check.Groups[3].Value);
        foreach (Match index in Regex.Matches(depositSql, @"CREATE UNIQUE INDEX (\w+) ON public\.(\w+)\((.*?)\)\s+WHERE ([^;]+);"))
        {
            var columns = SplitExpressions(index.Groups[3].Value);
            result.Tables[index.Groups[2].Value].Indexes.Add(new Index(index.Groups[1].Value,
                columns, true, index.Groups[4].Value, new bool[columns.Length]));
        }

        var staffSql = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schema", "20261117_025046_LOG_29_staff_workflow.sql"));
        foreach (Match alteration in Regex.Matches(staffSql, @"ALTER TABLE public\.(\w+)\s+((?:ADD COLUMN|ADD CONSTRAINT).*?);", RegexOptions.Singleline))
        {
            var name = alteration.Groups[1].Value;
            var table = result.Tables[name];
            foreach (var clause in SplitExpressions(alteration.Groups[2].Value))
            {
                var column = Regex.Match(clause, @"^ADD COLUMN (\w+) (bigint|timestamptz|varchar\(\d+\)|boolean)(.*)$");
                if (column.Success)
                {
                    var columnName = column.Groups[1].Value;
                    var modifiers = column.Groups[3].Value;
                    var defaultValue = Regex.Match(modifiers, @" DEFAULT (.+)$");
                    table.Columns.Add(columnName, new Column(column.Groups[2].Value,
                        !modifiers.Contains(" NOT NULL"), defaultValue.Success ? defaultValue.Groups[1].Value : null));
                    if (modifiers == " REFERENCES public.accounts(account_id) ON DELETE RESTRICT")
                        table.ForeignKeys.Add(new ForeignKey($"{name}_{columnName}_fkey",
                            [columnName], "accounts", ["account_id"], "RESTRICT"));
                    continue;
                }

                var check = Regex.Match(clause, @"^ADD CONSTRAINT (\w+) CHECK \((.*)\)$", RegexOptions.Singleline);
                if (!check.Success) throw new InvalidOperationException("Unrecognized Staff migration clause.");
                table.Checks[check.Groups[1].Value] = NormalizeWhitespace(check.Groups[2].Value.Trim());
            }
        }
        var ownerIndex = Regex.Match(staffSql, @"CREATE INDEX (\w+) ON public\.transport_requests \((.*?)\) WHERE ([^;]+);");
        Assert.True(ownerIndex.Success);
        var ownerColumns = SplitExpressions(ownerIndex.Groups[2].Value);
        result.Tables["transport_requests"].Indexes.Add(new Index(ownerIndex.Groups[1].Value,
            ownerColumns.Select(c => c.Split(' ')[0]).ToArray(), false, ownerIndex.Groups[3].Value,
            ownerColumns.Select(c => c.EndsWith(" DESC", StringComparison.Ordinal)).ToArray()));

        // LOG-29 forward migration removes the obsolete manually controlled readiness.
        result.Tables["drivers"].Columns.Remove("readiness");
        foreach (var key in new[] { "ck_driver_employment_ready", "ck_driver_vehicle_ready", "drivers_readiness_check" })
            result.Tables["drivers"].Checks.Remove(key);
        result.Tables["drivers"].Indexes.RemoveAll(i => i.Name == "ix_drivers_availability");
        result.Tables["drivers"].Indexes.Add(new Index("ix_drivers_availability", ["employment_status", "vehicle_type_id"], false, null, [false, false]));
        result.Tables["trips"].Checks["trips_status_check"] = result.Tables["trips"].Checks["trips_status_check"].Replace("'AWAITING_DRIVER_RESPONSE'::character varying, ", "");
        var planningSql = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schema", "20261124_210000_LOG_30_shared_trip_planning.sql"));
        foreach (Match column in Regex.Matches(planningSql, @"ADD COLUMN (\w+) (timestamptz|varchar\(64\)|jsonb) NULL"))
            result.Tables["trips"].Columns.Add(column.Groups[1].Value, new Column(column.Groups[2].Value, true, null));
        var planCheck = Regex.Match(planningSql, @"ADD CONSTRAINT ck_trip_explicit_plan CHECK \((.*?)\);", RegexOptions.Singleline);
        result.Tables["trips"].Checks["ck_trip_explicit_plan"] = NormalizeWhitespace(planCheck.Groups[1].Value.Trim());
        var execution = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schema", "20261125_210000_LOG_31_driver_trip_execution.sql"));
        foreach (Match alteration in Regex.Matches(execution, @"ALTER TABLE public\.(\w+)\s+(ADD COLUMN .*?);", RegexOptions.Singleline))
            foreach (var clause in SplitExpressions(alteration.Groups[2].Value))
            {
                var column = Regex.Match(clause, @"ADD COLUMN (\w+) (timestamptz|numeric\(\d+,\d+\)|text|uuid|boolean)(.*)");
                if (!column.Success) throw new InvalidOperationException("Unrecognized execution column migration.");
                result.Tables[alteration.Groups[1].Value].Columns.Add(column.Groups[1].Value,
                    new Column(column.Groups[2].Value, !column.Groups[3].Value.Contains("NOT NULL"), column.Groups[3].Value.Contains("DEFAULT false") ? "false" : null));
            }
        foreach (Match check in Regex.Matches(execution, @"ALTER TABLE public\.(\w+) ADD CONSTRAINT (\w+) CHECK\s*\((.*?)\);", RegexOptions.Singleline))
            result.Tables[check.Groups[1].Value].Checks.Add(check.Groups[2].Value, NormalizeWhitespace(check.Groups[3].Value));
        foreach (Match index in Regex.Matches(execution, @"CREATE (UNIQUE )?INDEX (\w+) ON public\.(\w+)\((.*?)\)(?: WHERE (.*?))?;"))
        {
            // The additive GPS outbox is outside this dump-based model comparison; the PostgreSQL retention suite covers it.
            if (index.Groups[3].Value == "gps_realtime_outbox") continue;
            var columns = SplitExpressions(index.Groups[4].Value);
            result.Tables[index.Groups[3].Value].Indexes.Add(new Index(index.Groups[2].Value,
                columns.Select(c => c.Split(' ')[0]).ToArray(), index.Groups[1].Success,
                index.Groups[5].Success ? index.Groups[5].Value : null, columns.Select(c => c.EndsWith(" DESC")).ToArray()));
        }
        var depot = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"Schema","20261127_090000_LOG_31_depot_chain_and_buffer_policy.sql"));
        foreach (Match alteration in Regex.Matches(depot,@"ALTER TABLE public\.(\w+)\s+(ADD COLUMN .*?);",RegexOptions.Singleline))
        foreach (var clause in SplitExpressions(alteration.Groups[2].Value))
        {
            var table=result.Tables[alteration.Groups[1].Value];
            var column=Regex.Match(clause,@"^ADD COLUMN (\w+) (integer|bigint|timestamptz|numeric\(\d+,\d+\)|text|double precision)");
            if(column.Success) {
                var name=column.Groups[1].Value;
                table.Columns.Add(name,new Column(column.Groups[2].Value,true,null));
                var fk=Regex.Match(clause,@"REFERENCES public\.(\w+)\((\w+)\) ON DELETE (RESTRICT)");
                if(fk.Success)table.ForeignKeys.Add(new ForeignKey(alteration.Groups[1].Value+"_"+name+"_fkey",[name],fk.Groups[1].Value,[fk.Groups[2].Value],fk.Groups[3].Value));
            }
            else {
                var check=Regex.Match(clause,@"^ADD CONSTRAINT (\w+) CHECK\s*\((.*)\)$",RegexOptions.Singleline);
                Assert.True(check.Success);table.Checks[check.Groups[1].Value]=NormalizeWhitespace(check.Groups[2].Value.Trim());
            }
        }
        foreach(Match check in Regex.Matches(depot,@"ALTER TABLE public\.(\w+) ADD CONSTRAINT (\w+) CHECK\s*\((.*?)\);",RegexOptions.Singleline))
            result.Tables[check.Groups[1].Value].Checks[check.Groups[2].Value]=NormalizeWhitespace(check.Groups[3].Value.Trim());
        foreach(Match index in Regex.Matches(depot,@"CREATE (UNIQUE )?INDEX (\w+) ON public\.(\w+)\((.*?)\)(?:\s+WHERE (.*?))?;",RegexOptions.Singleline))
        {
            var columns=SplitExpressions(index.Groups[4].Value);
            result.Tables[index.Groups[3].Value].Indexes.Add(new Index(index.Groups[2].Value,columns,index.Groups[1].Success,
                index.Groups[5].Success ? NormalizeWhitespace(index.Groups[5].Value.Trim()) : null,new bool[columns.Length]));
        }
        var operations=File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"Schema","20261202_160000_LOG_33_operational_close_and_redelivery.sql"));
        Assert.Contains("RENAME COLUMN condition TO legacy_condition",operations);
        Assert.Contains("ALTER COLUMN legacy_condition DROP NOT NULL",operations);
        // Archival classification and the SQL-owned completion actor/measurement ledger are not EF write-model properties.
        // Fresh/upgrade PostgreSQL regressions check those preserved columns and their guards directly.
        var handoverItems=result.Tables["return_handover_items"];
        handoverItems.Columns.Remove("condition");handoverItems.Checks.Remove("return_handover_items_condition_check");
        var weight=Regex.Match(operations,@"ADD COLUMN weight_kg (numeric\(\d+,\d+\)) CHECK\(([^)]+)\)");Assert.True(weight.Success);
        handoverItems.Columns.Add("weight_kg",new Column(weight.Groups[1].Value,true,null));
        handoverItems.Checks.Add("return_handover_items_weight_kg_check",NormalizeWhitespace(weight.Groups[2].Value));
        var dispatch=File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"Schema","20261206_160230_LOG_33_request_dispatched_status.sql"));
        var dispatchCheck=Regex.Match(dispatch,@"ADD CONSTRAINT transport_requests_status_check\s+CHECK\s*\((.*?)\);",RegexOptions.Singleline);
        Assert.True(dispatchCheck.Success);
        result.Tables["transport_requests"].Checks["transport_requests_status_check"]=NormalizeWhitespace(dispatchCheck.Groups[1].Value);
        var finalPayment=File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"Schema","20261208_120000_LOG_34_final_payment.sql"));
        var paymentAlter=Regex.Match(finalPayment,@"ALTER TABLE public\.payment_transactions\s+(.*?);",RegexOptions.Singleline);
        Assert.True(paymentAlter.Success);
        var payments=result.Tables["payment_transactions"];
        foreach(var clause in SplitExpressions(paymentAlter.Groups[1].Value))
        {
            var column=Regex.Match(clause,@"^ADD COLUMN (\w+) (bigint|uuid)(?: REFERENCES public\.(\w+)\((\w+)\))?$");
            if(column.Success)
            {
                payments.Columns.Add(column.Groups[1].Value,new Column(column.Groups[2].Value,true,null));
                if(column.Groups[3].Success)
                    payments.ForeignKeys.Add(new ForeignKey($"payment_transactions_{column.Groups[1].Value}_fkey",
                        [column.Groups[1].Value],column.Groups[3].Value,[column.Groups[4].Value],"NO ACTION"));
                continue;
            }
            var drop=Regex.Match(clause,@"^DROP CONSTRAINT (\w+)$");
            if(drop.Success){Assert.True(payments.Checks.Remove(drop.Groups[1].Value));continue;}
            var check=Regex.Match(clause,@"^ADD CONSTRAINT (\w+) CHECK \((.*)\)$",RegexOptions.Singleline);
            if(!check.Success)throw new InvalidOperationException("Unrecognized LOG-34 payment migration clause.");
            payments.Checks.Add(check.Groups[1].Value,NormalizeWhitespace(check.Groups[2].Value));
        }
        var finalIndexes=Regex.Matches(finalPayment,@"CREATE UNIQUE INDEX (\w+) ON public\.payment_transactions\((.*?)\) WHERE ([^;]+);");
        Assert.Equal(2,finalIndexes.Count);
        foreach(Match index in finalIndexes)
        {
            var columns=SplitExpressions(index.Groups[2].Value);
            payments.Indexes.Add(new Index(index.Groups[1].Value,columns,true,index.Groups[3].Value,new bool[columns.Length]));
        }
        var cancellationSql=File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"Schema","20261219_170000_LOG_40_cancel_unassigned_framework_trip.sql"));
        var statusCheck=Regex.Match(cancellationSql,@"ADD CONSTRAINT trips_status_check CHECK\s*\((.*?)\);",RegexOptions.Singleline);
        Assert.True(statusCheck.Success);
        result.Tables["trips"].Checks["trips_status_check"]=NormalizeWhitespace(statusCheck.Groups[1].Value);

        // LOG-40 deltas on base tables: customers, transport_requests, payment_transactions.
        var log40Sql = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schema", "20261219_150000_LOG_40_regular_customer_workflow.sql"));
        Assert.Contains("ADD COLUMN is_regular boolean NOT NULL DEFAULT false", log40Sql);
        result.Tables["customers"].Columns.Add("is_regular", new Column("boolean", false, "false"));

        var reqTable = result.Tables["transport_requests"];
        reqTable.Columns.Add("framework_agreement_id", new Column("bigint", true, null));
        reqTable.Columns.Add("source_template_id", new Column("bigint", true, null));
        reqTable.Columns.Add("agreed_total_amount", new Column("numeric(18,2)", true, null));
        reqTable.Columns.Add("pricing_vehicle_type_id", new Column("bigint", true, null));
        reqTable.Columns.Add("framework_price_basis", new Column("jsonb", true, null));
        reqTable.Columns.Add("framework_priced_at", new Column("timestamptz", true, null));
        reqTable.ForeignKeys.Add(new ForeignKey("transport_requests_framework_agreement_id_fkey", ["framework_agreement_id"], "customer_framework_agreements", ["agreement_id"], "RESTRICT"));
        reqTable.ForeignKeys.Add(new ForeignKey("transport_requests_source_template_id_fkey", ["source_template_id"], "customer_order_templates", ["template_id"], "SET NULL"));
        reqTable.ForeignKeys.Add(new ForeignKey("transport_requests_pricing_vehicle_type_id_fkey", ["pricing_vehicle_type_id"], "vehicle_types", ["vehicle_type_id"], "RESTRICT"));
        reqTable.Indexes.Add(new Index("ix_transport_requests_framework_agreement", ["framework_agreement_id"], false, "framework_agreement_id IS NOT NULL", [false]));
        foreach (Match reqCheck in Regex.Matches(log40Sql, @"ADD CONSTRAINT (ck_request_framework_\w+)\s+CHECK\s*\((.*?)\)(?=,|\s*;)", RegexOptions.Singleline))
        {
            reqTable.Checks[reqCheck.Groups[1].Value] = NormalizeWhitespace(reqCheck.Groups[2].Value.Trim())
                .Replace("( ", "(")
                .Replace(" )", ")");
        }

        var payTable = result.Tables["payment_transactions"];
        Assert.Contains("ALTER COLUMN contract_id DROP NOT NULL", log40Sql);
        payTable.Columns["contract_id"] = payTable.Columns["contract_id"] with { Nullable = true };
        payTable.Columns.Add("request_id", new Column("bigint", true, null));
        payTable.ForeignKeys.Add(new ForeignKey("payment_transactions_request_id_fkey", ["request_id"], "transport_requests", ["request_id"], "RESTRICT"));
        var payXorCheck = Regex.Match(log40Sql, @"ADD CONSTRAINT ck_payment_target_xor\s+CHECK\s*\((.*?)\)\s*;", RegexOptions.Singleline);
        Assert.True(payXorCheck.Success);
        payTable.Checks["ck_payment_target_xor"] = NormalizeWhitespace(payXorCheck.Groups[1].Value.Trim());
        payTable.Indexes.Add(new Index("ux_payment_request_one_exact_success", ["request_id", "purpose"], true, "request_id IS NOT NULL AND status = 'SUCCESS' AND amount_comparison_status = 'EXACT'", [false, false]));
        payTable.Indexes.Add(new Index("uq_final_pending_request", ["request_id"], true, "request_id IS NOT NULL AND purpose = 'FINAL_PAYMENT' AND status = 'PENDING'", [false]));
        payTable.Indexes.Add(new Index("ix_payments_request", ["request_id", "purpose", "status"], false, "request_id IS NOT NULL", [false, false, false]));
        return result;
    }

    internal static string[] SplitExpressions(string input)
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
