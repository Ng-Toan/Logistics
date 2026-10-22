using Npgsql;

namespace Logistics.Infrastructure.Persistence.Migrations;

internal static class LegacySchemaVerifier
{
    // OID/owner/runtime sequence values are deliberately excluded. Definitions, identity,
    // validation/enabled flags and function attributes are included, not just object names.
    internal const string CatalogSql = """
        SELECT string_agg(line, E'\n' ORDER BY line COLLATE "C") FROM (
          SELECT jsonb_build_array('relation',c.relname,c.relkind,c.relrowsecurity,c.relforcerowsecurity,c.relpersistence,c.reloptions)::text line
          FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
          WHERE n.nspname='public' AND c.relkind IN ('r','p','v','m','S','f')
          UNION ALL
          SELECT jsonb_build_array('column',c.relname,a.attnum,a.attname,format_type(a.atttypid,a.atttypmod),a.attnotnull,a.attidentity,a.attgenerated,pg_get_expr(d.adbin,d.adrelid))::text
          FROM pg_attribute a JOIN pg_class c ON c.oid=a.attrelid JOIN pg_namespace n ON n.oid=c.relnamespace
          LEFT JOIN pg_attrdef d ON d.adrelid=a.attrelid AND d.adnum=a.attnum
          WHERE n.nspname='public' AND c.relkind IN ('r','p','v','m','f') AND a.attnum>0 AND NOT a.attisdropped
          UNION ALL
          SELECT jsonb_build_array('constraint',c.relname,co.conname,co.contype,co.convalidated,pg_get_constraintdef(co.oid,true))::text
          FROM pg_constraint co JOIN pg_class c ON c.oid=co.conrelid JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='public'
          UNION ALL
          SELECT jsonb_build_array('index',c.relname,pg_get_indexdef(c.oid),i.indisvalid,i.indisready)::text
          FROM pg_index i JOIN pg_class c ON c.oid=i.indexrelid JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='public'
          UNION ALL
          SELECT jsonb_build_array('function',p.proname,pg_get_function_identity_arguments(p.oid),replace(replace(pg_get_functiondef(p.oid),E'\r\n',E'\n'),E'\r',E'\n'),p.proconfig,p.prosecdef,p.proisstrict,p.proleakproof,p.provolatile,p.proparallel,p.procost)::text
          FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace WHERE n.nspname='public' AND p.prokind IN ('f','p')
          UNION ALL
          SELECT jsonb_build_array('trigger',c.relname,t.tgname,t.tgenabled,pg_get_triggerdef(t.oid,true))::text
          FROM pg_trigger t JOIN pg_class c ON c.oid=t.tgrelid JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='public' AND NOT t.tgisinternal
          UNION ALL
          SELECT jsonb_build_array('sequence',c.relname,format_type(s.seqtypid,NULL),s.seqstart,s.seqincrement,s.seqmax,s.seqmin,s.seqcache,s.seqcycle)::text
          FROM pg_sequence s JOIN pg_class c ON c.oid=s.seqrelid JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='public'
        ) objects
        """;

    internal static string Fingerprint(NpgsqlConnection connection) => MigrationCatalog.Hash(
        (string?)Scalar(connection, CatalogSql) ?? "");

    internal static void Verify(NpgsqlConnection connection, MigrationCatalog catalog)
    {
        if ((bool)Scalar(connection, """
            SELECT EXISTS (SELECT 1 FROM pg_namespace WHERE nspname !~ '^pg_'
                AND nspname NOT IN ('public','information_schema'))
            OR EXISTS (SELECT 1 FROM pg_type t JOIN pg_namespace n ON n.oid=t.typnamespace
                WHERE n.nspname='public' AND t.typtype IN ('e','d'))
            """)!)
            throw new MigrationValidationException("Unexpected schemas/types require manual review before legacy adoption.");
        if (Fingerprint(connection) != catalog.ExpectedLegacySchemaHash)
            throw new MigrationValidationException("Legacy schema does not match the verified full 20261018 milestone. Partial/unknown milestones require manual review; no history was written.");
        // No vehicle/demo/Admin seed is required for migration ownership. Preserve all existing rows.
        if (!(bool)Scalar(connection, """
            SELECT NOT EXISTS (SELECT 1 FROM public.work_schedules
                WHERE extract(isodow FROM period_start)<>1 OR period_end<>period_start+6)
              AND (SELECT CASE WHEN is_called THEN last_value ELSE last_value-1 END FROM public.customer_code_seq)
                >= COALESCE((SELECT max(substring(customer_code FROM 4)::bigint)
                    FROM public.customers WHERE customer_code ~ '^CUS[0-9]{6}$'),0)
            """)!)
            throw new MigrationValidationException("Legacy schedule/customer sequence data requires operator review; no history was written.");
    }

    internal static object? Scalar(NpgsqlConnection connection, string sql)
    {
        using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 30 };
        return command.ExecuteScalar();
    }
}
