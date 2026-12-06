# Running repository tests

LOG-36 AI assistant configuration, private PostgreSQL fixture, MCP protocol tests and WPF smoke steps are documented in the [AI assistant handoff](AI_ASSISTANT_LOG36.md). It uses a separate loopback cluster on port 55436 and only runs when `LOGISTICS_LOG36_DISPOSABLE=1`; no real Gemini key is needed for automated tests.

The follow-up includes authenticated MVC POST validation, persisted conversation cards and their upgrade/backfill tests, plus native WPF conversation rendering and interaction tests with synthetic data. See the same handoff for current results and screenshots.

The [LOG-36 optimization handoff](reviews/LOG36_OPTIMIZATION_20261205.md) covers attempt-level telemetry, lookup/draft purposes, waiting turns, no-progress regressions, the workflow migration and measured before/after results. Historical review probes now assert corrected behavior; baseline evidence is retained separately.

The [LOG-36 conversational intent follow-up](reviews/LOG36_INTENT_20261205.md) covers Vietnamese clause/negation handling, proposal context, natural clarification replies without a classification model call, measured call counts and regression results.

The LOG-36 fixture uses a PostgreSQL session advisory lock around migration status, bootstrap/upgrade, full AI-column verification and the Admin seed, including across test processes. `LOGISTICS_LOG36_DATABASE_NAME` selects an already-created, owned `log36_ai_*` database (default `log36_ai_managed_tests`); only the database name is configurable, never a real connection string. Run the AI group with normal test parallelism. Existing unjournaled/partially created schemas fail explicitly; use a new test database instead of resetting or replaying unjournaled SQL.

Run from the repository root on Windows (the solution includes real WPF test assemblies):

```powershell
dotnet restore Logistics.sln
dotnet build Logistics.sln --configuration Release --no-restore
dotnet test Logistics.sln --configuration Release --no-build --no-restore --verbosity minimal
node --test tests/Logistics.UnitTests/Geospatial/map-render.test.cjs tests/Logistics.UnitTests/Geospatial/map-visuals.test.cjs
git diff --check
```

The JavaScript tests use a controlled DOM/Leaflet environment, not WebView2. WPF client tests use fake HTTP; they do not manipulate the desktop or log in. API policy tests use the actual middleware/controller routing with TestServer and an isolated InMemory database; production-service workflow tests below use actual PostgreSQL. Email transports are fake or blocked, and automatic tests do not call Photon/CARTO/public routing providers.

## PostgreSQL opt-in

Set `LOGISTICS_TEST_DATABASE` privately in the current terminal; do not print/save a real connection string or put it in Git. In the reviewed environment it points to **test_logistics_week1**, container `logistics-postgres`, localhost port **5433**. Never use **LogisticsDB** or another project database. Confirm `SELECT current_database()` and schema before running write tests.

The test database must have the reference schema, both existing LOG-17 outbox migrations and the LOG-20 customer-code sequence migration. Inspect whether each object exists before applying a script: the LOG-20 sequence creation is not idempotent. This review needed no migrations. No `EnsureCreated`, DROP SCHEMA, TRUNCATE or volume reset is appropriate for the PostgreSQL suite.

`PostgreSqlFact` skips if the variable is absent; do not treat that run as PostgreSQL verified. Existing customer tests require `test_*`; mapping tests also permit `entity_sync_*`. `WeekOneDatabase` accepts **only test_logistics_week1**, rechecks `current_database()` before setup, and resolves real production services from DI without starting hosts, workers or seeders. Driver/realtime tests require exactly one existing **active test Admin**; they read its ID only, never modify it or use its credentials. Auth tests create isolated Driver accounts because the SQL permits only one Admin. JWT test lifetimes are explicit: access 15 minutes, password-change 10 minutes, refresh 7 days; lockout 15 minutes after 5 failures, temporary fixture passwords 24 hours.

```powershell
$env:LOGISTICS_TEST_DATABASE = '<private connection string to verified test database>'
try {
    dotnet test Logistics.sln -c Release --no-build --no-restore -v minimal
} finally {
    Remove-Item Env:LOGISTICS_TEST_DATABASE -ErrorAction SilentlyContinue
}
```

Preserve/restore a prior environment value when embedding this in an existing script. Fixtures use random ownership prefixes, separate contexts for concurrent requests and a controllable clock. New auth/driver/realtime fixtures remove only their own accounts, drivers and refresh tokens in a transaction; they do **not** delete/disable append-only audit history. Identity sequences can advance. Existing LOG-20 tests intentionally leave unique customers/tokens/requests in the dedicated test database; repeated full-suite runs accumulate those records. Do not run this suite against operational data or broadly delete test tables to clean it.

The unauthorized GPS test builds a real trip assigned to another Driver, with verified customer, cargo, accepted quotation/contract, exact successful deposit, active vehicle, published shift and accepted offer. All reference-schema triggers remain enabled. Trip/financial/schedule setup runs in a READ COMMITTED transaction rolled back on disposal, including failure; immutable assignment history is never deleted. Account cleanup always disposes its ServiceProvider in `finally`, even if cleanup fails.

`Run-Log20Tests.ps1` is an older disposable-container runner. It creates a separate database/container and removes that container. It is not the runner used for the supplied persistent `test_logistics_week1`, and currently loads only schema + LOG-20 migration rather than both LOG-17 outbox migrations. Do not use it as proof that the integrated suite was prepared correctly; this review leaves the script unchanged.

## Identity regression fixed in the follow-up review, 07/10/2026

`AccessPolicyRegressionTests.SubOnlyDriverTokenCanReachOfferValidation` now passes after the specifically authorized controller fix: account ID uses `NameIdentifier` or `sub` with safe parsing. It verifies preserved claims and `/api/auth/me` success before offer validation. Normal identity reaches 400 validation; missing/malformed identity returns 401. Matching-role PasswordChangeOnly tokens are denied by access policies, and a previously issued unexpired password-change token is rejected after changing the password through the actual API authentication pipeline. These pipeline tests use an isolated InMemory database; PostgreSQL workflow/trigger tests are separate. See [audit report](../docs/reviews/REPOSITORY_TEST_AUDIT_2026-10-07.md).

If a running API locks the usual Release output, build/test into a local separate output without stopping it:

```powershell
dotnet build Logistics.sln -c Release --no-restore '-p:BaseOutputPath=D:/C#/Project/Logistics/.artifacts/audit-recheck/' -v minimal
# LOGISTICS_TEST_DATABASE must already be supplied privately as described above.
dotnet test Logistics.sln -c Release --no-build --no-restore '-p:BaseOutputPath=D:/C#/Project/Logistics/.artifacts/audit-recheck/' -v minimal
```

This does not update the already running API process. No desktop UI smoke or GitHub CI run is implied.

GitHub CI currently runs .NET build/test, but does not configure this PostgreSQL database or invoke the map Node tests. A successful local run is not a GitHub CI result.
