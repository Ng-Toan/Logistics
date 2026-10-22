param([Parameter(Mandatory)][string]$ResultsDirectory, [string]$Configuration = 'Release', [string]$ArtifactsDirectory)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$resolvedResults = [IO.Path]::GetFullPath($ResultsDirectory)
if ($resolvedResults.StartsWith($repoRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or $resolvedResults -eq $repoRoot) {
    throw 'Test logs/results must be outside the repository.'
}
New-Item -ItemType Directory -Force -Path $resolvedResults | Out-Null
if ($ArtifactsDirectory) {
    $ArtifactsDirectory = [IO.Path]::GetFullPath($ArtifactsDirectory)
    if ($ArtifactsDirectory.StartsWith($repoRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or $ArtifactsDirectory -eq $repoRoot) {
        throw 'Test build artifacts must be outside the repository.'
    }
}
$containerName = 'logistics-log23-tests-' + [Guid]::NewGuid().ToString('N').Substring(0, 12)
$previousDatabase = $env:LOGISTICS_TEST_DATABASE
$previousLog21Database = $env:LOGISTICS_LOG21_TEST_DATABASE
$previousConnection = $env:ConnectionStrings__DefaultConnection
$previousExpected = $env:Migrations__ExpectedDatabase
$previousDbUpDatabase = $env:LOGISTICS_DBUP_TEST_DATABASE
$containerCreated = $false
$testExitCode = 1

function Invoke-TestDocker {
    & docker @args
    if ($LASTEXITCODE -ne 0) { throw "Test Docker command failed: $($args[0])" }
}

try {
    Invoke-TestDocker run --detach --name $containerName --publish '127.0.0.1::5432' `
        --env POSTGRES_USER=log23_test --env POSTGRES_PASSWORD=log23-test-only `
        --env POSTGRES_DB=test_logistics_week1 postgres:18-alpine
    $containerCreated = $true
    $ready = $false
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        & docker exec $containerName pg_isready -h 127.0.0.1 -U log23_test -d test_logistics_week1 *> $null
        if ($LASTEXITCODE -eq 0) { $ready = $true; break }
        Start-Sleep -Seconds 1
    }
    if (-not $ready) { throw 'Dedicated PostgreSQL test container did not become ready.' }
    Invoke-TestDocker exec $containerName createdb -U log23_test test_log21_log23_review
    Invoke-TestDocker exec $containerName createdb -U log23_test test_dbup_runner
    $inspection = Invoke-TestDocker inspect $containerName
    $container = @($inspection | ConvertFrom-Json)[0]
    $mapping = $container.NetworkSettings.Ports.'5432/tcp' | Select-Object -First 1
    if ($mapping.HostIp -ne '127.0.0.1' -or $mapping.HostPort -notmatch '^\d+$') {
        throw 'Cannot determine dedicated local PostgreSQL port.'
    }
    foreach ($database in @('test_logistics_week1', 'test_log21_log23_review')) {
        $identity = Invoke-TestDocker exec $containerName psql -X -At -U log23_test -d $database -c 'SELECT current_database()'
        if ($identity -ne $database) { throw 'Dedicated test database identity mismatch.' }
        # One shared DbUp runner; do not also replay the historical SQL list.
        $env:ConnectionStrings__DefaultConnection = "Host=127.0.0.1;Port=$($mapping.HostPort);Database=$database;Username=log23_test;Password=log23-test-only"
        $env:Migrations__ExpectedDatabase = $database
        $migrationArguments = @('run', '--project', (Join-Path $repoRoot 'src/Backend/Logistics.Api'),
            '--configuration', $Configuration, '--no-build', '--no-restore', '--no-launch-profile')
        if ($ArtifactsDirectory) { $migrationArguments += @('--artifacts-path', $ArtifactsDirectory) }
        & dotnet @migrationArguments -- --database-command bootstrap
        if ($LASTEXITCODE -ne 0) { throw 'DbUp test database bootstrap failed.' }
        $schema = Invoke-TestDocker exec $containerName psql -X -At -U log23_test -d $database -c "SELECT count(*) FROM pg_constraint WHERE conrelid='public.work_schedules'::regclass AND conname='ck_work_schedules_full_week'; SELECT count(*) FROM pg_indexes WHERE schemaname='public' AND indexname='ux_work_schedules_week'; SELECT count(*) FROM information_schema.columns WHERE table_schema='public' AND table_name='request_stops' AND column_name='location_confirmed_at'; SELECT count(*) FROM information_schema.columns WHERE table_schema='public' AND table_name='transport_requests' AND column_name IN ('approved_by_account_id','rejected_at','rejected_by_account_id','rejection_reason','deleted_at','deleted_by_account_id');"
        if (($schema -join ',') -ne '1,1,1,6') { throw 'Baseline + LOG-21/LOG-22/LOG-23 migration verification failed.' }
    }
    Invoke-TestDocker exec $containerName psql -X -q -v ON_ERROR_STOP=1 -U log23_test -d test_logistics_week1 -c "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('log23-test-admin',repeat('x',60),'ADMIN','ACTIVE',false);"
    $inspection = Invoke-TestDocker inspect $containerName
    $container = @($inspection | ConvertFrom-Json)[0]
    $mapping = $container.NetworkSettings.Ports.'5432/tcp' | Select-Object -First 1
    if ($mapping.HostIp -ne '127.0.0.1' -or $mapping.HostPort -notmatch '^\d+$') { throw 'Invalid test-only port mapping.' }
    $env:LOGISTICS_TEST_DATABASE = "Host=127.0.0.1;Port=$($mapping.HostPort);Database=test_logistics_week1;Username=log23_test;Password=log23-test-only"
    $env:LOGISTICS_LOG21_TEST_DATABASE = "Host=127.0.0.1;Port=$($mapping.HostPort);Database=test_log21_log23_review;Username=log23_test;Password=log23-test-only"
    $env:LOGISTICS_DBUP_TEST_DATABASE = "Host=127.0.0.1;Port=$($mapping.HostPort);Database=test_dbup_runner;Username=log23_test;Password=log23-test-only"
    $env:ConnectionStrings__DefaultConnection = $previousConnection
    $env:Migrations__ExpectedDatabase = $previousExpected
    $testArguments = @('test', (Join-Path $repoRoot 'Logistics.sln'), '--configuration', $Configuration, '--no-build', '--no-restore',
        '--logger', 'trx;LogFilePrefix=log23', '--results-directory', $resolvedResults)
    if ($ArtifactsDirectory) { $testArguments += @('--artifacts-path', $ArtifactsDirectory) }
    & dotnet @testArguments
    $testExitCode = $LASTEXITCODE
}
finally {
    $env:LOGISTICS_TEST_DATABASE = $previousDatabase
    $env:LOGISTICS_LOG21_TEST_DATABASE = $previousLog21Database
    $env:LOGISTICS_DBUP_TEST_DATABASE = $previousDbUpDatabase
    $env:ConnectionStrings__DefaultConnection = $previousConnection
    $env:Migrations__ExpectedDatabase = $previousExpected
    if ($containerCreated) {
        # Remove only the disposable container created by this invocation; no shared volumes.
        & docker rm --force --volumes $containerName | Out-Null
        if ($LASTEXITCODE -ne 0) { Write-Warning "Could not remove test container $containerName" }
    }
}
exit $testExitCode
