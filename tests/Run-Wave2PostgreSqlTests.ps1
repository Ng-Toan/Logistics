[CmdletBinding()]
param(
    [string]$PostgresBin = (Join-Path $env:ProgramFiles 'PostgreSQL\18\bin'),
    [string]$Configuration = 'Release',
    [switch]$NoRestore,
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'
foreach ($tool in @('initdb.exe', 'pg_ctl.exe', 'createdb.exe')) {
    if (-not (Test-Path -LiteralPath (Join-Path $PostgresBin $tool) -PathType Leaf)) {
        throw "Không tìm thấy $tool. Truyền -PostgresBin trỏ tới thư mục bin của PostgreSQL 18."
    }
}

$initdb = Join-Path $PostgresBin 'initdb.exe'
$pgCtl = Join-Path $PostgresBin 'pg_ctl.exe'
$createDb = Join-Path $PostgresBin 'createdb.exe'
$testProject = Join-Path $PSScriptRoot 'Logistics.IntegrationTests\Logistics.IntegrationTests.csproj'
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$testRoot = Join-Path $tempRoot ('wave2-pg-' + [guid]::NewGuid().ToString('N'))
$dataDirectory = Join-Path $testRoot 'postgres'
$passwordFile = Join-Path $testRoot 'init-password'
$anchor = 'test_dbup_wave2'
$previousDbUp = $env:LOGISTICS_DBUP_TEST_DATABASE
$previousPassword = $env:PGPASSWORD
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
    & $initdb -D $dataDirectory -A scram-sha-256 -U wave2test "--pwfile=$passwordFile" --encoding=UTF8 --no-locale | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Không khởi tạo được PostgreSQL kiểm thử Wave 2.' }
    Remove-Item -LiteralPath $passwordFile

    & $pgCtl -D $dataDirectory -l (Join-Path $testRoot 'postgres.log') -o "-h 127.0.0.1 -p $port" -w start
    if ($LASTEXITCODE -ne 0) { throw 'Không khởi động được PostgreSQL kiểm thử Wave 2.' }
    $serverStarted = $true

    $env:PGPASSWORD = $password
    & $createDb -h 127.0.0.1 -p $port -U wave2test $anchor
    if ($LASTEXITCODE -ne 0) { throw 'Không tạo được database kiểm thử Wave 2.' }
    $env:PGPASSWORD = $previousPassword
    $env:LOGISTICS_DBUP_TEST_DATABASE = "Host=127.0.0.1;Port=$port;Database=$anchor;Username=wave2test;Password=$password"

    $filter = @(
        'FullyQualifiedName~Wave2',
        'FullyQualifiedName~DatabaseMigrationTests',
        'FullyQualifiedName~StaffWorkspaceMigrationTests',
        'FullyQualifiedName~RoutePricingTests',
        'FullyQualifiedName~Log40MigrationAndTriggerPostgreSqlTests',
        'FullyQualifiedName~DriverOverhaulPostgreSqlTests'
    ) -join '|'
    $arguments = @(
        'test', $testProject,
        '--configuration', $Configuration,
        '--filter', $filter,
        '--verbosity', 'minimal',
        '-m:1',
        '-nr:false'
    )
    if ($NoBuild) { $arguments += '--no-build' }
    if ($NoRestore) { $arguments += '--no-restore' }
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw 'Bộ kiểm thử PostgreSQL Wave 2 có ca thất bại.' }
}
finally {
    $env:LOGISTICS_DBUP_TEST_DATABASE = $previousDbUp
    $env:PGPASSWORD = $previousPassword
    if ($serverStarted) {
        & $pgCtl -D $dataDirectory -m fast -w stop
        if ($LASTEXITCODE -ne 0) {
            $keepFiles = $true
            Write-Warning "Chưa dừng được PostgreSQL kiểm thử Wave 2. Dữ liệu tạm ở $testRoot."
        }
    }
    $resolved = (Resolve-Path -LiteralPath $testRoot -ErrorAction SilentlyContinue).ProviderPath
    if (-not $keepFiles -and $resolved -and $resolved.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase) -and (Split-Path $resolved -Leaf) -match '^wave2-pg-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
