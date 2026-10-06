param([string]$Configuration = 'Release')

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$containerName = 'logistics-log20-tests-' + [Guid]::NewGuid().ToString('N').Substring(0, 12)
$previousDatabase = $env:LOGISTICS_TEST_DATABASE
$containerCreated = $false
$testExitCode = 1

try {
    # These credentials belong only to a disposable test container.
    $containerId = & docker run --detach --name $containerName `
        --publish '127.0.0.1::5432' `
        --env POSTGRES_USER=log20_test `
        --env POSTGRES_PASSWORD=log20-test-only `
        --env POSTGRES_DB=test_log20 postgres:18-alpine
    if ($LASTEXITCODE -ne 0) { throw 'Cannot start PostgreSQL test container.' }
    $containerCreated = $true

    $ready = $false
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        & docker exec $containerName pg_isready -U log20_test -d test_log20 *> $null
        if ($LASTEXITCODE -eq 0) { $ready = $true; break }
        Start-Sleep -Seconds 1
    }
    if (-not $ready) { throw 'PostgreSQL test container did not become ready.' }

    $scripts = @(
        (Join-Path $repoRoot 'database/reference/logistics_schema_reference.sql'),
        (Join-Path $repoRoot 'database/migrations/LOG-20_customer_code_sequence.sql')
    )
    foreach ($script in $scripts) {
        # psql must process the pg_dump backslash commands, not EF ExecuteSqlRaw.
        & docker cp $script "${containerName}:/tmp/log20-schema.sql"
        if ($LASTEXITCODE -ne 0) { throw "Cannot copy SQL script: $script" }
        & docker exec $containerName psql -q -v ON_ERROR_STOP=1 -U log20_test -d test_log20 -f /tmp/log20-schema.sql
        if ($LASTEXITCODE -ne 0) { throw "Cannot apply SQL script: $script" }
    }

    $inspection = & docker inspect $containerName
    if ($LASTEXITCODE -ne 0) { throw 'Cannot inspect PostgreSQL test container.' }
    $container = @($inspection | ConvertFrom-Json)[0]
    $mapping = $container.NetworkSettings.Ports.'5432/tcp' | Select-Object -First 1
    if ($mapping.HostIp -ne '127.0.0.1' -or $mapping.HostPort -notmatch '^\d+$') {
        throw 'Cannot determine the local test database port.'
    }
    $port = $mapping.HostPort
    $env:LOGISTICS_TEST_DATABASE = "Host=127.0.0.1;Port=$port;Database=test_log20;Username=log20_test;Password=log20-test-only"

    & dotnet test (Join-Path $repoRoot 'Logistics.sln') --configuration $Configuration --verbosity minimal
    $testExitCode = $LASTEXITCODE
}
finally {
    $env:LOGISTICS_TEST_DATABASE = $previousDatabase
    if ($containerCreated) {
        # Only remove the exact container this script successfully created.
        & docker rm --force $containerName | Out-Null
        if ($LASTEXITCODE -ne 0) { Write-Warning "Could not remove test container $containerName" }
    }
}

exit $testExitCode
