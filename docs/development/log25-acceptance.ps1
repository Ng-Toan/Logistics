# Preparation only: default Plan performs no setup, SQL, container or PostgreSQL test.
# Use a NEW PowerShell terminal. No setx, User Secrets, compose or source config edits.
param(
    [ValidateSet('Plan','Provision','Schema','PgTests','Publish','Api','Wpf')]
    [string]$Action = 'Plan',
    [switch]$SeedData
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$log25Repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$log25Root = Join-Path $env:LOCALAPPDATA 'Logistics-Log25-Acceptance'
$log25Container = 'log25-pg-test'
$log25Volume = 'log25_pg_test_data'
$log25AutoDb = 'test_log25_part1'
$log25ManualDb = 'test_log25_manual'
$log25Role = 'log25_runner'
$log25Manifest = @(
    '20261006_log17_gps_realtime_outbox.sql',
    '20261006_log17_offer_realtime_outbox.sql',
    'LOG-20_customer_code_sequence.sql',
    'LOG-21_request_stop_location_confirmation.sql',
    '20261017_log23_weekly_schedule.sql',
    '20261018_request_review_soft_delete.sql',
    '20261029_120001_LOG-25_manual_quotation_and_contracts.sql'
)
function Invoke-Log25Docker {
    & docker @args
    if ($LASTEXITCODE -ne 0) { throw 'Docker command failed. Stop; do not continue.' }
}
function Invoke-Log25Dotnet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw 'dotnet command failed. Stop; do not continue.' }
}
function New-Log25SigningKey {
    # RandomNumberGenerator.GetBytes(int) is unavailable in Windows PowerShell 5.1.
    $generator=[System.Security.Cryptography.RandomNumberGenerator]::Create()
    try {
        $bytes=New-Object byte[] 48
        $generator.GetBytes($bytes)
        return [Convert]::ToBase64String($bytes)
    } finally { $generator.Dispose() }
}
function Assert-Log25TestResults([string]$File) {
    if (!(Test-Path -LiteralPath $File)) { throw 'Missing test results; not acceptance evidence.' }
    [xml]$trx=Get-Content -LiteralPath $File -Raw
    $counts=$trx.TestRun.ResultSummary.Counters
    if ([int]$counts.executed -le 0 -or [int]$counts.failed -ne 0 -or [int]$counts.notExecuted -ne 0) {
        throw 'Test run failed, selected no tests, or skipped tests. Do not mark PostgreSQL acceptance passed.'
    }
}
function Assert-Log25Container {
    $owner = Invoke-Log25Docker inspect $log25Container --format '{{index .Config.Labels "log25.acceptance"}}'
    if ($owner.Trim() -ne 'part1') { throw 'Wrong container owner label. Do not use it.' }
    $binding = Invoke-Log25Docker port $log25Container 5432/tcp
    if ($binding.Trim() -ne '127.0.0.1:55425') { throw 'Wrong loopback/port binding.' }
    $mount = Invoke-Log25Docker inspect $log25Container --format '{{range .Mounts}}{{println .Name .Destination}}{{end}}'
    if ($mount.Trim() -ne "$log25Volume /var/lib/postgresql") { throw 'Unexpected volume; do not modify this container.' }
    $major = Invoke-Log25Docker exec $log25Container psql -X -At -U postgres -d postgres -c "SELECT current_setting('server_version_num')::int/10000;"
    if ($major.Trim() -ne '18') { throw 'PostgreSQL major 18 required.' }
}
function Assert-Log25Db([string]$Name) {
    Assert-Log25Container
    if ($Name -notin @($log25AutoDb,$log25ManualDb)) { throw 'Database outside acceptance allowlist.' }
    $identity = Invoke-Log25Docker exec $log25Container psql -X -At -v ON_ERROR_STOP=1 -U $log25Role -d $Name -c 'SELECT current_database();'
    if ($identity.Trim() -ne $Name) { throw 'Connected database identity mismatch.' }
}
function New-Log25Connection([string]$Name) {
    Assert-Log25Db $Name
    $secure = Read-Host 'Password for test role log25_runner (never application password)' -AsSecureString
    $settings = [System.Data.Common.DbConnectionStringBuilder]::new()
    $settings['Host']='127.0.0.1'; $settings['Port']='55425'; $settings['Database']=$Name
    $settings['Username']=$log25Role
    $settings['Password']=[System.Net.NetworkCredential]::new('', $secure).Password
    $settings['SSL Mode']='Disable'; $settings['Multiplexing']='false'; $settings['Include Error Detail']='false'
    return $settings.ConnectionString # caller assigns; never print this value
}
function New-Log25Directories {
    foreach ($directory in @($log25Root,(Join-Path $log25Root 'inbox'),(Join-Path $log25Root 'keyring'),(Join-Path $log25Root 'results'))) {
        New-Item -ItemType Directory -Path $directory -Force | Out-Null
    }
}
function Invoke-Log25SqlFile([string]$Name,[string]$File,[bool]$SingleTransaction) {
    Assert-Log25Db $Name
    Invoke-Log25Docker cp $File "${log25Container}:/tmp/log25-reviewed.sql"
    $psqlArgs = @('exec',$log25Container,'psql','-X','-v','ON_ERROR_STOP=1','-U',$log25Role,'-d',$Name)
    if ($SingleTransaction) { $psqlArgs += '--single-transaction' }
    $psqlArgs += @('-f','/tmp/log25-reviewed.sql')
    Invoke-Log25Docker @psqlArgs
}
switch ($Action) {
    'Plan' {
        Write-Output "Repository: $log25Repo"
        Write-Output "Container: $log25Container; volume: $log25Volume; PostgreSQL: 18; 127.0.0.1:55425 -> 5432"
        Write-Output "Automated DB: $log25AutoDb; manual API/WPF DB: $log25ManualDb; owner: $log25Role"
        Write-Output "API: https://localhost:57252; isolated output/inbox/keyring/results: $log25Root"
        Write-Output 'Order: Provision -> Schema -> PgTests -> Publish -> Api -SeedData (terminal A) -> Wpf (terminal B)'
        Write-Output 'No commands above have been executed by Plan. Review every migration before Schema.'
    }
    'Provision' {
        # MUTATES: creates one dedicated container/volume, test role and TWO empty databases.
        $containers = @(Invoke-Log25Docker ps -a --format '{{.Names}}')
        $volumes = @(Invoke-Log25Docker volume ls --format '{{.Name}}')
        if ($log25Container -in $containers -or $log25Volume -in $volumes) { throw 'Name already exists. Do not reuse unknown data.' }
        if (Get-NetTCPConnection -State Listen -LocalPort 55425 -ErrorAction SilentlyContinue) { throw 'Port 55425 is in use.' }
        $secure = Read-Host 'NEW bootstrap password for isolated PostgreSQL container' -AsSecureString
        $previous = [Environment]::GetEnvironmentVariable('POSTGRES_PASSWORD','Process')
        try {
            $env:POSTGRES_PASSWORD = [System.Net.NetworkCredential]::new('', $secure).Password
            Invoke-Log25Docker run --detach --name $log25Container --label log25.acceptance=part1 --publish 127.0.0.1:55425:5432 --env POSTGRES_PASSWORD --mount "type=volume,source=$log25Volume,target=/var/lib/postgresql" postgres:18-alpine
        } finally { [Environment]::SetEnvironmentVariable('POSTGRES_PASSWORD',$previous,'Process') }
        $ready=$false
        for ($attempt=0; $attempt -lt 30; $attempt++) {
            & docker exec $log25Container pg_isready -U postgres -d postgres *> $null
            if ($LASTEXITCODE -eq 0) { $ready=$true; break }
            Start-Sleep -Seconds 1
        }
        if (!$ready) { throw 'PostgreSQL not ready; inspect this test container only. Do not continue.' }
        Assert-Log25Container
        Invoke-Log25Docker exec -it $log25Container createuser -U postgres --no-superuser --no-createdb --no-createrole -P $log25Role
        foreach ($db in @($log25AutoDb,$log25ManualDb)) {
            Invoke-Log25Docker exec $log25Container createdb -U postgres -O $log25Role -T template0 $db
            Invoke-Log25Docker exec $log25Container psql -X -v ON_ERROR_STOP=1 -U postgres -d postgres -c "REVOKE CONNECT ON DATABASE $db FROM PUBLIC; GRANT CONNECT ON DATABASE $db TO $log25Role;"
            Assert-Log25Db $db
        }
    }
    'Schema' {
        # MUTATES: baseline + explicit ordered manifest, only into the TWO EMPTY test DBs.
        foreach ($db in @($log25AutoDb,$log25ManualDb)) {
            Assert-Log25Db $db
            $existing = Invoke-Log25Docker exec $log25Container psql -X -At -U $log25Role -d $db -c "SELECT count(*) FROM information_schema.tables WHERE table_schema='public';"
            if ($existing.Trim() -ne '0') { throw "DB $db is not empty. Do not rerun the full manifest." }
        }
        foreach ($db in @($log25AutoDb,$log25ManualDb)) {
            Invoke-Log25SqlFile $db (Join-Path $log25Repo 'database/reference/logistics_schema_reference.sql') $true
            for ($i=0; $i -lt $log25Manifest.Count; $i++) {
                # First six are legacy scripts. The consolidated LOG-25 file use caller transactions.
                Invoke-Log25SqlFile $db (Join-Path $log25Repo "database/migrations/$($log25Manifest[$i])") ($i -ge 6)
            }
        }
        Write-Output 'Review applied object checks before tests. A failure is NOT a reason to rerun the whole manifest.'
    }
    'PgTests' {
        # MUTATES: only synthetic rows in test_log25_part1; fake mail/protection, controlled clock.
        New-Log25Directories
        $runResults=Join-Path (Join-Path $log25Root 'results') ([Guid]::NewGuid().ToString('N'))
        $oldDb=[Environment]::GetEnvironmentVariable('LOGISTICS_LOG25_TEST_DATABASE','Process')
        $oldOpt=[Environment]::GetEnvironmentVariable('LOGISTICS_LOG25_ALLOW_WRITE_TESTS','Process')
        try {
            $env:LOGISTICS_LOG25_TEST_DATABASE=New-Log25Connection $log25AutoDb
            $env:LOGISTICS_LOG25_ALLOW_WRITE_TESTS='YES'
            Invoke-Log25Dotnet test (Join-Path $log25Repo 'tests/Logistics.IntegrationTests/Logistics.IntegrationTests.csproj') --no-restore --filter 'FullyQualifiedName~QuotationPostgreSqlPreflightTests' --results-directory $runResults --logger 'trx;LogFileName=log25-preflight.trx'
            Assert-Log25TestResults (Join-Path $runResults 'log25-preflight.trx')
            Invoke-Log25Dotnet test (Join-Path $log25Repo 'tests/Logistics.IntegrationTests/Logistics.IntegrationTests.csproj') --no-restore --filter 'FullyQualifiedName~QuotationPostgreSqlWorkflowTests|FullyQualifiedName~ContractFoundationPostgreSqlTests' --results-directory $runResults --logger 'trx;LogFileName=log25-workflows.trx'
            Assert-Log25TestResults (Join-Path $runResults 'log25-workflows.trx')
        } finally {
            [Environment]::SetEnvironmentVariable('LOGISTICS_LOG25_TEST_DATABASE',$oldDb,'Process')
            [Environment]::SetEnvironmentVariable('LOGISTICS_LOG25_ALLOW_WRITE_TESTS',$oldOpt,'Process')
        }
    }
    'Publish' {
        # MUTATES: creates isolated runnable copies only. No source appsettings/User Secrets edits.
        New-Log25Directories
        Invoke-Log25Dotnet publish (Join-Path $log25Repo 'src/Backend/Logistics.Api/Logistics.Api.csproj') --no-restore -c Debug -o (Join-Path $log25Root 'api')
        Invoke-Log25Dotnet publish (Join-Path $log25Repo 'src/Frontend/Logistics.Admin.Wpf/Logistics.Admin.Wpf.csproj') --no-restore -c Debug -o (Join-Path $log25Root 'wpf')
        $copy = Join-Path $log25Root 'wpf/appsettings.json'
        $config = Get-Content -LiteralPath $copy -Raw | ConvertFrom-Json
        $config.Api.BaseUrl = 'https://localhost:57252/'
        $config | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath $copy -Encoding utf8
        Write-Output "Only isolated WPF copy points at https://localhost:57252/. Original files unchanged."
    }
    'Api' {
        # MUTATES on launch: manual test DB (if -SeedData), test keys, local captured mail.
        # No launch profile; no Development environment/User Secrets; never SMTP.
        Assert-Log25Db $log25ManualDb
        New-Log25Directories
        $dll=Join-Path $log25Root 'api/Logistics.Api.dll'
        if (!(Test-Path -LiteralPath $dll)) { throw 'Run Publish first.' }
        if (Get-NetTCPConnection -State Listen -LocalPort 57252 -ErrorAction SilentlyContinue) { throw 'API port 57252 already in use.' }
        $values=@{
            'ASPNETCORE_ENVIRONMENT'='Log25Acceptance'; 'DOTNET_ENVIRONMENT'='Log25Acceptance'
            'ConnectionStrings__DefaultConnection'=(New-Log25Connection $log25ManualDb)
            'Jwt__Issuer'='Log25.Acceptance'; 'Jwt__Audience'='Log25.Acceptance'
            'Jwt__SigningKey'=(New-Log25SigningKey)
            'Smtp__Host'='unused.invalid'; 'Smtp__Port'='587'; 'Smtp__Username'='unused-test-only'; 'Smtp__Password'='unused-test-only'
            'Smtp__FromEmail'='log25-test@example.invalid'; 'Smtp__FromName'='LOCAL CAPTURE ONLY'
            'CustomerEmailVerification__TokenLifetimeHours'='24'; 'CustomerEmailVerification__VerificationUrl'='https://localhost:57252/customer/verify-email'
            'QuotationDelivery__Enabled'='true'; 'QuotationDelivery__PublicBaseUrl'='https://localhost:57252/'
            'QuotationDelivery__KeyRingPath'=(Join-Path $log25Root 'keyring'); 'QuotationDelivery__ApplicationName'='Logistics.Log25Acceptance'
            'QuotationDelivery__LeaseSeconds'='120'; 'QuotationDelivery__SmtpTimeoutSeconds'='60'; 'QuotationDelivery__PollSeconds'='5'
            'Log25Acceptance__InboxPath'=(Join-Path $log25Root 'inbox'); 'Log25Acceptance__SeedData'=$SeedData.ToString()
            'DevelopmentAdmin__Username'='log25.admin'
        }
        if ($SeedData) {
            $secure=Read-Host 'NEW temporary password for synthetic log25.admin (8+ chars, first seed only)' -AsSecureString
            $values['DevelopmentAdmin__TemporaryPassword']=[System.Net.NetworkCredential]::new('', $secure).Password
        }
        $previous=@{}
        foreach ($key in $values.Keys) { $previous[$key]=[Environment]::GetEnvironmentVariable($key,'Process') }
        try {
            foreach ($key in $values.Keys) { [Environment]::SetEnvironmentVariable($key,$values[$key],'Process') }
            Write-Output 'STARTING LOG25 ACCEPTANCE: test_log25_manual; LOCAL FILE MAIL ONLY; Ctrl+C to stop.'
            Invoke-Log25Dotnet $dll --urls 'https://localhost:57252'
        } finally { foreach ($key in $previous.Keys) { [Environment]::SetEnvironmentVariable($key,$previous[$key],'Process') } }
    }
    'Wpf' {
        # Opens ONLY the isolated published WPF, with the test-only copied configuration.
        $exe=Join-Path $log25Root 'wpf/Logistics.Admin.Wpf.exe'
        if (!(Test-Path -LiteralPath $exe)) { throw 'Run Publish first.' }
        $config=Get-Content -LiteralPath (Join-Path $log25Root 'wpf/appsettings.json') -Raw | ConvertFrom-Json
        if ($config.Api.BaseUrl -ne 'https://localhost:57252/') { throw 'Wrong API in isolated WPF config.' }
        Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe) -WindowStyle Normal
    }
}
