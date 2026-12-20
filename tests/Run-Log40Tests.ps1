[CmdletBinding()]
param(
    [string]$PostgresBin = (Join-Path $env:ProgramFiles 'PostgreSQL\18\bin'),
    [switch]$IncludeRegression,
    [switch]$NoRestore,
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
foreach ($tool in @('initdb.exe', 'pg_ctl.exe', 'createdb.exe')) {
    if (-not (Test-Path -LiteralPath (Join-Path $PostgresBin $tool) -PathType Leaf)) {
        throw "Khong tim thay $tool. Truyen -PostgresBin tro toi thu muc bin cua PostgreSQL 18."
    }
}

$initdb = Join-Path $PostgresBin 'initdb.exe'
$pgCtl = Join-Path $PostgresBin 'pg_ctl.exe'
$createDb = Join-Path $PostgresBin 'createdb.exe'
$testProject = Join-Path $PSScriptRoot 'Logistics.IntegrationTests\Logistics.IntegrationTests.csproj'
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$testRoot = Join-Path $tempRoot ('log40-test-' + [guid]::NewGuid().ToString('N'))
$dataDirectory = Join-Path $testRoot 'postgres'
$passwordFile = Join-Path $testRoot 'init-password'
$anchor = 'test_dbup_log40'
$log25Db = 'test_log25_reg'
$previousConnection = $env:LOGISTICS_DBUP_TEST_DATABASE
$previousPassword = $env:PGPASSWORD
$previousApiConnection = $env:ConnectionStrings__DefaultConnection
$previousExpectedDatabase = $env:Migrations__ExpectedDatabase
$previousLog25Connection = $env:LOGISTICS_LOG25_TEST_DATABASE
$previousLog25Allow = $env:LOGISTICS_LOG25_ALLOW_WRITE_TESTS
$serverStarted = $false
$keepFiles = $false

New-Item -ItemType Directory -Path $testRoot | Out-Null
try {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    try { $port = $listener.LocalEndpoint.Port }
    finally { $listener.Stop() }

    $password = [guid]::NewGuid().ToString('N')
    [IO.File]::WriteAllText($passwordFile, $password)
    & $initdb -D $dataDirectory -A scram-sha-256 -U log40test "--pwfile=$passwordFile" --encoding=UTF8 --no-locale | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Khong khoi tao duoc PostgreSQL kiem thu LOG-40.' }
    Remove-Item -LiteralPath $passwordFile

    & $pgCtl -D $dataDirectory -l (Join-Path $testRoot 'postgres.log') -o "-h 127.0.0.1 -p $port" -w start
    if ($LASTEXITCODE -ne 0) { throw 'Khong khoi dong duoc PostgreSQL kiem thu LOG-40.' }
    $serverStarted = $true

    $env:PGPASSWORD = $password
    & $createDb -h 127.0.0.1 -p $port -U log40test $anchor
    if ($LASTEXITCODE -ne 0) { throw 'Khong tao duoc database kiem thu LOG-40.' }
    if ($IncludeRegression) {
        & $createDb -h 127.0.0.1 -p $port -U log40test $log25Db
        if ($LASTEXITCODE -ne 0) { throw 'Khong tao duoc database hoi quy LOG-25.' }
    }
    $env:PGPASSWORD = $previousPassword
    $env:LOGISTICS_DBUP_TEST_DATABASE = "Host=127.0.0.1;Port=$port;Database=$anchor;Username=log40test;Password=$password"

    if ($IncludeRegression) {
        $apiProject = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\Backend\Logistics.Api\Logistics.Api.csproj'
        $buildArgs = @('build', $apiProject, '--configuration', $Configuration, '-m:1', '-nr:false')
        if ($NoRestore) { $buildArgs += '--no-restore' }
        & dotnet @buildArgs
        if ($LASTEXITCODE -ne 0) { throw 'Build Logistics.Api that bai.' }
        $log25Connection = "Host=127.0.0.1;Port=$port;Database=$log25Db;Username=log40test;Password=$password"
        $env:ConnectionStrings__DefaultConnection = $log25Connection
        $env:Migrations__ExpectedDatabase = $log25Db
        & dotnet run --project $apiProject --configuration $Configuration --no-build --no-launch-profile -- --database-command bootstrap
        if ($LASTEXITCODE -ne 0) { throw "Bootstrap database hoi quy $log25Db that bai." }
        $env:ConnectionStrings__DefaultConnection = $previousApiConnection
        $env:Migrations__ExpectedDatabase = $previousExpectedDatabase
        $env:LOGISTICS_LOG25_TEST_DATABASE = $log25Connection
        $env:LOGISTICS_LOG25_ALLOW_WRITE_TESTS = 'YES'
    }

    $filter = 'FullyQualifiedName~Log40|FullyQualifiedName~FastTrackOrderWorkflowTests'
    if ($IncludeRegression) {
        $filter += '|FullyQualifiedName~ContractFoundationPostgreSqlTests|FullyQualifiedName~ContractOperationsPostgreSqlTests|FullyQualifiedName~TransportRequestReviewPostgreSqlTests|FullyQualifiedName~RoutePricingTests|FullyQualifiedName~DriverPayrollTests'
    }

    $arguments = @('test', $testProject, '--configuration', $Configuration, '--filter', $filter, '--verbosity', 'minimal', '-m:1', '-nr:false')
    if ($NoRestore) { $arguments += '--no-restore' }
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw 'Bo kiem thu LOG-40 co ca that bai hoac khong build duoc.' }
}
finally {
    $env:LOGISTICS_DBUP_TEST_DATABASE = $previousConnection
    $env:PGPASSWORD = $previousPassword
    $env:ConnectionStrings__DefaultConnection = $previousApiConnection
    $env:Migrations__ExpectedDatabase = $previousExpectedDatabase
    $env:LOGISTICS_LOG25_TEST_DATABASE = $previousLog25Connection
    $env:LOGISTICS_LOG25_ALLOW_WRITE_TESTS = $previousLog25Allow
    if ($serverStarted) {
        & $pgCtl -D $dataDirectory -m fast -w stop
        if ($LASTEXITCODE -ne 0) {
            $keepFiles = $true
            Write-Warning "Chua dung duoc PostgreSQL kiem thu. Du lieu tam o $testRoot."
        }
    }
    $resolved = (Resolve-Path -LiteralPath $testRoot -ErrorAction SilentlyContinue).ProviderPath
    if (-not $keepFiles -and $resolved -and $resolved.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase) -and (Split-Path $resolved -Leaf) -match '^log40-test-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
