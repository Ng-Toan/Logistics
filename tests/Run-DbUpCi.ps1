param(
    [string]$ResultsDirectory,
    [string]$ArtifactsDirectory,
    [string]$NuGetConfig,
    [string]$PackageCache,
    [string]$DatabasePassword = 'dbup-ci-test-only',
    [switch]$NoRestore
)

$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (!$ResultsDirectory) { $ResultsDirectory = Join-Path $repo 'TestResults/dbup' }
if (!$ArtifactsDirectory) { $ArtifactsDirectory = Join-Path $repo '.artifacts/dbup-ci' }
$ResultsDirectory = [IO.Path]::GetFullPath($ResultsDirectory)
$ArtifactsDirectory = [IO.Path]::GetFullPath($ArtifactsDirectory)

# Strict fixed loopback disposable target; never accept arbitrary connection strings.
$targetHost = '127.0.0.1'
$targetPort = 55432
$targetDatabase = 'test_dbup_ci'
$targetUser = 'dbup_test'
if ($targetDatabase -cne 'test_dbup_ci' -or -not $targetDatabase.StartsWith('test_dbup_', [StringComparison]::Ordinal)) {
    throw "Refusing unsafe database name: $targetDatabase."
}

$connectionString = "Host=$targetHost;Port=$targetPort;Database=$targetDatabase;Username=$targetUser;Password=$DatabasePassword"

# Explicit inventory mapping every [DbUpFact] file to its exact xUnit filter.
$suiteFiles = [ordered]@{
    'AiAssistant/AiCustomerSearchPostgreSqlTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.AiAssistant.AiCustomerSearchPostgreSqlTests'
    'Contracts/ContractOperationsPostgreSqlTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Contracts.ContractOperationsPostgreSqlTests'
    'Customers/CustomerWorkflowTests.cs' = 'FullyQualifiedName=Logistics.IntegrationTests.Customers.CustomerPhonePostgreSqlTests.Legacy_phone_survives_other_edits_but_changed_phone_must_validate_before_any_write'
    'Drivers/DriverOverhaulPostgreSqlTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Drivers.DriverOverhaulPostgreSqlTests'
    'Drivers/DriverPayrollTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Drivers.DriverPayrollTests'
    'Notifications/NotificationInboxPostgreSqlTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Notifications.NotificationInboxPostgreSqlTests'
    'Persistence/DatabaseMigrationTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Persistence.DatabaseMigrationTests'
    'Pricing/RoutePricingTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Pricing.RoutePricingTests'
    'RegularCustomers/FastTrackOrderWorkflowTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.RegularCustomers.FastTrackOrderWorkflowTests'
    'RegularCustomers/Log40MigrationAndTriggerPostgreSqlTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.RegularCustomers.Log40MigrationAndTriggerPostgreSqlTests'
    'RegularCustomers/Log40RegularCustomerPostgreSqlTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.RegularCustomers.Log40RegularCustomerPostgreSqlTests'
    'Reports/AdoNetReportReaderPostgreSqlTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Reports.AdoNetReportReaderPostgreSqlTests'
    'Reports/ReportsPostgreSqlTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Reports.ReportsPostgreSqlTests'
    'Schedules/HeavyTruckSchedulePostgreSqlTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Schedules.HeavyTruckSchedulePostgreSqlTests'
    'Settings/SystemSettingsPostgreSqlTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Settings.SystemSettingsPostgreSqlTests'
    'Staff/StaffWorkflowHttpTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Staff.StaffWorkflowHttpTests'
    'Staff/StaffWorkspaceHttpTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Staff.StaffWorkflowHttpTests'
    'Staff/StaffWorkspaceMigrationTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Staff.StaffWorkspaceMigrationTests'
    'Wave1/Wave1BackendPostgreSqlTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Wave1.Wave1BackendPostgreSqlTests'
    'Wave2/Wave2Batch2aWorkersPostgreSqlTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Wave2.Wave2Batch2aWorkersPostgreSqlTests'
    'Wave2/Wave2Batch2bWorkersPostgreSqlTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Wave2.Wave2Batch2bWorkersPostgreSqlTests'
    'Wave2/Wave2Batch4aPlanningPostgreSqlTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Wave2.Wave2Batch4aPlanningPostgreSqlTests'
    'Wave2/Wave2Batch4bExecutionAndIncidentsPostgreSqlTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Wave2.Wave2Batch4bExecutionAndIncidentsPostgreSqlTests'
    'Wave2/Wave2Batch4cOperationsAndPayrollPostgreSqlTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Wave2.Wave2Batch4cOperationsAndPayrollPostgreSqlTests'
    'Wave2/Wave2Batch5aDashboardAndReportsPostgreSqlTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Wave2.Wave2Batch5aDashboardAndReportsPostgreSqlTests'
    'Wave2/Wave2Batch5bFinalPaymentsAndReadOnlyPostgreSqlTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Wave2.Wave2Batch5bFinalPaymentsAndReadOnlyPostgreSqlTests'
    'Wave2/Wave2MigrationAndTriggerPostgreSqlTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Wave2.Wave2MigrationAndTriggerPostgreSqlTests'
    'Wave2/Wave2QuotationPricingConcurrencyTests.cs' = 'FullyQualifiedName~Logistics.IntegrationTests.Wave2.Wave2QuotationPricingConcurrencyTests'
}

$integrationRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'Logistics.IntegrationTests'))
$discovered = @()
foreach ($file in (Get-ChildItem -LiteralPath $integrationRoot -Recurse -Filter '*.cs' -File)) {
    $source = [IO.File]::ReadAllText($file.FullName)
    if ($source -match '\[DbUpFact\]') {
        $relative = $file.FullName.Substring($integrationRoot.Length).TrimStart('\', '/').Replace('\', '/')
        $discovered += $relative
    }
}

$missingFromInventory = @($discovered | Where-Object { -not $suiteFiles.Contains($_) } | Sort-Object)
if ($missingFromInventory.Count -gt 0) {
    throw "Discovered [DbUpFact] files missing from Run-DbUpCi.ps1 inventory: $($missingFromInventory -join ', ')"
}

$expected = 0
foreach ($relative in $suiteFiles.Keys) {
    $fullPath = Join-Path $integrationRoot ($relative.Replace('/', [IO.Path]::DirectorySeparatorChar))
    if (-not (Test-Path -LiteralPath $fullPath -PathType Leaf)) {
        throw "Inventory file does not exist: $relative"
    }

    $source = [IO.File]::ReadAllText($fullPath)
    $dbUpCount = [regex]::Matches($source, '\[DbUpFact\]').Count
    $theoryCount = [regex]::Matches($source, '\[(?:Theory|DbUpTheory|PostgreSqlTheory)\b').Count
    if ($theoryCount -gt 0) {
        throw "Unexpected theory declaration in DbUp inventory file $relative; update Run-DbUpCi.ps1 inventory logic."
    }

    $expected += $dbUpCount
    if ($relative -ne 'Customers/CustomerWorkflowTests.cs') {
        $expected += [regex]::Matches($source, '\[Fact\]').Count
    }
}

if ($expected -lt 1) {
    throw 'Expected DbUp test count must be positive.'
}

$filter = ($suiteFiles.Values | Select-Object -Unique) -join '|'

[void][IO.Directory]::CreateDirectory($ResultsDirectory)
$temporaryRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$taskProfile = Join-Path $temporaryRoot ('dbup-ci-' + [Guid]::NewGuid().ToString('N'))
foreach ($part in @('', 'Temp', 'AppData/Roaming', 'AppData/Local', 'ProgramData')) {
    [void][IO.Directory]::CreateDirectory((Join-Path $taskProfile $part))
}

try {
    if (!$NuGetConfig) {
        $NuGetConfig = Join-Path $taskProfile 'NuGet.Config'
        [IO.File]::WriteAllText($NuGetConfig, '<configuration><packageSources><clear/><add key="nuget.org" value="https://api.nuget.org/v3/index.json"/></packageSources></configuration>')
    }
    if (!$PackageCache) { $PackageCache = Join-Path $taskProfile 'packages' }

    $windows = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT
    $dotnetName = if ($windows) { 'dotnet.exe' } else { 'dotnet' }
    $dotnetCommand = Get-Command $dotnetName -CommandType Application -ErrorAction Stop | Select-Object -First 1
    $dotnet = $dotnetCommand.Source
    if ([string]::IsNullOrWhiteSpace($dotnet) -or !(Test-Path -LiteralPath $dotnet -PathType Leaf)) {
        throw 'The selected dotnet executable is not an existing file.'
    }

    $values = @{
        HOME = $taskProfile; USERPROFILE = $taskProfile; DOTNET_CLI_HOME = $taskProfile
        APPDATA = (Join-Path $taskProfile 'AppData/Roaming'); LOCALAPPDATA = (Join-Path $taskProfile 'AppData/Local')
        TEMP = (Join-Path $taskProfile 'Temp'); TMP = (Join-Path $taskProfile 'Temp'); TMPDIR = (Join-Path $taskProfile 'Temp')
        DOTNET_ENVIRONMENT = 'Testing'; ASPNETCORE_ENVIRONMENT = 'Testing'
        DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'; DOTNET_CLI_TELEMETRY_OPTOUT = '1'; DOTNET_NOLOGO = '1'
        NUGET_PACKAGES = [IO.Path]::GetFullPath($PackageCache); MSBUILDDISABLENODEREUSE = '1'
    }

    if ($windows) {
        $values['SystemRoot'] = 'C:\Windows'; $values['WINDIR'] = 'C:\Windows'; $values['SystemDrive'] = 'C:'
        $values['COMSPEC'] = 'C:\Windows\System32\cmd.exe'
        $values['ProgramFiles'] = 'C:\Program Files'; $values['ProgramFiles(x86)'] = 'C:\Program Files (x86)'
        $values['ProgramW6432'] = 'C:\Program Files'; $values['ProgramData'] = Join-Path $taskProfile 'ProgramData'
        $values['PATH'] = (Split-Path $dotnet) + ';C:\Windows\System32;C:\Windows'
    }
    else {
        $values['PATH'] = (Split-Path $dotnet) + ':/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin'
        $values['LANG'] = 'C.UTF-8'
        # Installed by the Linux CI job; explicitly forward only these public font paths.
        $values['LOGISTICS_CONTRACT_FONT_REGULAR'] = '/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf'
        $values['LOGISTICS_CONTRACT_FONT_BOLD'] = '/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf'
        foreach ($fontKey in @('LOGISTICS_CONTRACT_FONT_REGULAR', 'LOGISTICS_CONTRACT_FONT_BOLD')) {
            if (!(Test-Path -LiteralPath $values[$fontKey] -PathType Leaf)) {
                throw 'Linux PDF tests require fonts-dejavu-core. Install it before running this suite.'
            }
        }
    }

    function Quote-NativeArgument([string]$value) {
        if ($value -notmatch '[\s"]' -and $value.Length -gt 0) { return $value }
        $quoted = [regex]::Replace($value, '(\\*)"', '$1$1\"')
        $quoted = [regex]::Replace($quoted, '(\\+)$', '$1$1')
        return '"' + $quoted + '"'
    }

    function Invoke-IsolatedDotnet([string]$name, [string[]]$arguments, [bool]$testOptIn = $false) {
        $start = [Diagnostics.ProcessStartInfo]::new()
        $start.FileName = $dotnet
        $start.WorkingDirectory = $repo
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $start.EnvironmentVariables.Clear()
        foreach ($entry in $values.GetEnumerator()) {
            $start.EnvironmentVariables[$entry.Key] = $entry.Value
        }
        if ($testOptIn) {
            $start.EnvironmentVariables['LOGISTICS_DBUP_TEST_DATABASE'] = $connectionString
        }
        if ($PSVersionTable.PSVersion.Major -ge 7) {
            foreach ($argument in $arguments) { $start.ArgumentList.Add($argument) }
        }
        else {
            $start.Arguments = ($arguments | ForEach-Object { Quote-NativeArgument $_ }) -join ' '
        }

        [IO.File]::WriteAllLines((Join-Path $ResultsDirectory ($name + '-argv.txt')), $arguments)
        $process = [Diagnostics.Process]::Start($start)
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        $log = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
        [IO.File]::WriteAllText((Join-Path $ResultsDirectory ($name + '.log')), $log)
        Write-Output $log
        if ($process.ExitCode -ne 0) { throw "$name failed with exit code $($process.ExitCode)." }
    }

    $project = 'tests/Logistics.IntegrationTests/Logistics.IntegrationTests.csproj'
    $common = @(
        '--artifacts-path', $ArtifactsDirectory,
        '--disable-build-servers', '-m:1',
        '-p:UseSharedCompilation=false', '-p:NuGetAudit=false',
        ('-p:CustomAfterMicrosoftCommonTargets=' + (Join-Path $PSScriptRoot 'Log31.ExcludePrivateSettings.targets'))
    )

    if (-not $NoRestore) {
        Invoke-IsolatedDotnet 'restore' (@('restore', $project, '--configfile', $NuGetConfig) + $common)
    }

    Invoke-IsolatedDotnet 'build' (@('build', $project, '-c', 'Release', '--no-restore') + $common)

    $trxName = 'dbup-' + [Guid]::NewGuid().ToString('N') + '.trx'
    Invoke-IsolatedDotnet 'test' (@(
        'test', $project, '-c', 'Release', '--no-build', '--no-restore',
        '--filter', $filter,
        '--logger', ('trx;LogFileName=' + $trxName),
        '--results-directory', $ResultsDirectory
    ) + $common) $true

    [xml]$trx = [IO.File]::ReadAllText((Join-Path $ResultsDirectory $trxName))
    $results = @($trx.TestRun.Results.UnitTestResult)
    $nonPassed = @($results | Where-Object { $_.outcome -ne 'Passed' })
    if ($results.Count -lt 1 -or $results.Count -ne $expected -or $nonPassed.Count -ne 0) {
        throw "DbUp CI gate failed: expected=$expected, results=$($results.Count), nonPassed=$($nonPassed.Count). Skips and partial runs are failures."
    }

    $summary = "Verified target ${targetHost}:${targetPort}/${targetDatabase} as $targetUser; $expected/$expected DbUp tests passed across $($suiteFiles.Count) files, 0 failed, 0 skipped."
    [IO.File]::WriteAllText((Join-Path $ResultsDirectory 'verified-summary.txt'), $summary)
    Write-Output $summary
}
finally {
    $resolved = [IO.Path]::GetFullPath($taskProfile)
    if (!$resolved.StartsWith($temporaryRoot, [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($resolved) -notmatch '^dbup-ci-[a-f0-9]{32}$') {
        throw 'Refusing unsafe profile cleanup.'
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
