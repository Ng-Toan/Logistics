param([string]$Configuration = 'Debug')

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$containerName = 'logistics-log27-test-' + [Guid]::NewGuid().ToString('N').Substring(0, 12)
$oldConnection = $env:ConnectionStrings__DefaultConnection
$oldExpected = $env:Migrations__ExpectedDatabase
$oldTestDatabase = $env:LOGISTICS_LOG27_TEST_DATABASE
$oldDisposable = $env:LOGISTICS_LOG27_DISPOSABLE
$containerCreated = $false

function Invoke-TestDocker {
    & docker @args
    if ($LASTEXITCODE -ne 0) { throw "Docker command failed: $($args[0])" }
}

try {
    Invoke-TestDocker run --detach --name $containerName --publish '127.0.0.1::5432' `
        --env POSTGRES_USER=log27_test --env POSTGRES_PASSWORD=log27-test-only `
        --env POSTGRES_DB=test_log27_trip postgres:18-alpine
    $containerCreated = $true
    $ready = $false
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        & docker exec $containerName pg_isready -h 127.0.0.1 -U log27_test -d test_log27_trip *> $null
        if ($LASTEXITCODE -eq 0) { $ready = $true; break }
        Start-Sleep -Seconds 1
    }
    if (-not $ready) { throw 'Disposable LOG-27 PostgreSQL did not become ready.' }
    $inspection = Invoke-TestDocker inspect $containerName
    $container = @($inspection | ConvertFrom-Json)[0]
    $mapping = $container.NetworkSettings.Ports.'5432/tcp' | Select-Object -First 1
    if ($mapping.HostIp -ne '127.0.0.1' -or $mapping.HostPort -notmatch '^\d+$') {
        throw 'Cannot determine the disposable PostgreSQL port.'
    }
    $testConnection = "Host=127.0.0.1;Port=$($mapping.HostPort);Database=test_log27_trip;Username=log27_test;Password=log27-test-only"
    $env:ConnectionStrings__DefaultConnection = $testConnection
    $env:Migrations__ExpectedDatabase = 'test_log27_trip'
    & dotnet run --project (Join-Path $repoRoot 'src/Backend/Logistics.Api') `
        --configuration $Configuration --no-launch-profile -- --database-command bootstrap
    if ($LASTEXITCODE -ne 0) { throw 'Bootstrap of disposable LOG-27 database failed.' }
    $env:ConnectionStrings__DefaultConnection = $oldConnection
    $env:Migrations__ExpectedDatabase = $oldExpected
    $env:LOGISTICS_LOG27_TEST_DATABASE = $testConnection
    $env:LOGISTICS_LOG27_DISPOSABLE = '1'
    & dotnet test (Join-Path $repoRoot 'tests/Logistics.IntegrationTests/Logistics.IntegrationTests.csproj') `
        --configuration $Configuration --filter 'FullyQualifiedName~TripManagementPostgreSqlTests' --no-restore
    if ($LASTEXITCODE -ne 0) { throw 'LOG-27 PostgreSQL tests failed.' }
}
finally {
    $env:ConnectionStrings__DefaultConnection = $oldConnection
    $env:Migrations__ExpectedDatabase = $oldExpected
    $env:LOGISTICS_LOG27_TEST_DATABASE = $oldTestDatabase
    $env:LOGISTICS_LOG27_DISPOSABLE = $oldDisposable
    if ($containerCreated) {
        & docker rm --force --volumes $containerName | Out-Null
        if ($LASTEXITCODE -ne 0) { Write-Warning "Could not remove disposable test container $containerName" }
    }
}
