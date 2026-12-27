param(
    [string]$ResultsDirectory,
    [string]$ArtifactsDirectory,
    # Optional local offline configuration/cache; CI uses a new public-only config/profile.
    [string]$NuGetConfig,
    [string]$PackageCache,
    # Optional task-owned native PostgreSQL, verified by the existing native guard.
    [string]$NativeDataDirectory
)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (!$ResultsDirectory) { $ResultsDirectory = Join-Path $repo 'TestResults/log31' }
if (!$ArtifactsDirectory) { $ArtifactsDirectory = Join-Path $repo '.artifacts/log31-ci' }
$ResultsDirectory = [IO.Path]::GetFullPath($ResultsDirectory)
$ArtifactsDirectory = [IO.Path]::GetFullPath($ArtifactsDirectory)
if ($NativeDataDirectory) {
    $NativeDataDirectory = [IO.Path]::GetFullPath($NativeDataDirectory)
    $repoPrefix = $repo.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if (!$NativeDataDirectory.StartsWith($repoPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Refusing a native cluster outside the workspace.'
    }
    $relative = $NativeDataDirectory.Substring($repoPrefix.Length).Replace('\', '/')
    if ($relative -notmatch '\A\.artifacts/log33-depot-pg-[a-f0-9]{32}/data\z' -or
        !(Test-Path -LiteralPath $NativeDataDirectory -PathType Container)) {
        throw 'Refusing a native cluster outside the task-owned test directory.'
    }
}
[void][IO.Directory]::CreateDirectory($ResultsDirectory)
$temporaryRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$taskProfile = Join-Path $temporaryRoot ('log31-ci-' + [Guid]::NewGuid().ToString('N'))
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
    } else {
        $values['PATH'] = (Split-Path $dotnet) + ':/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin'
        $values['LANG'] = 'C.UTF-8'
        # LOG-31 includes real contract PDF fixtures as well as execution evidence.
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
        $start.FileName = $dotnet; $start.WorkingDirectory = $repo
        $start.UseShellExecute = $false; $start.CreateNoWindow = $true
        $start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true
        $start.EnvironmentVariables.Clear()
        foreach ($entry in $values.GetEnumerator()) { $start.EnvironmentVariables[$entry.Key] = $entry.Value }
        if ($testOptIn) {
            $start.EnvironmentVariables['LOGISTICS_LOG31_DISPOSABLE'] = '1'
            if ($NativeDataDirectory) {
                $start.EnvironmentVariables['LOGISTICS_DEPOT_PRECISION_NATIVE'] = '1'
                $start.EnvironmentVariables['LOGISTICS_DEPOT_PRECISION_DATA_DIRECTORY'] = $NativeDataDirectory
            }
        }
        if ($PSVersionTable.PSVersion.Major -ge 7) {
            foreach ($argument in $arguments) { $start.ArgumentList.Add($argument) }
        } else {
            $start.Arguments = ($arguments | ForEach-Object { Quote-NativeArgument $_ }) -join ' '
        }
        [IO.File]::WriteAllLines((Join-Path $ResultsDirectory ($name + '-argv.txt')), $arguments)
        $process = [Diagnostics.Process]::Start($start)
        $stdout = $process.StandardOutput.ReadToEndAsync(); $stderr = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        $log = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
        [IO.File]::WriteAllText((Join-Path $ResultsDirectory ($name + '.log')), $log)
        Write-Output $log
        if ($process.ExitCode -ne 0) { throw "$name failed with exit code $($process.ExitCode)." }
    }
    $project = 'tests/Logistics.IntegrationTests/Logistics.IntegrationTests.csproj'
    $common = @('--artifacts-path', $ArtifactsDirectory, '--disable-build-servers', '-m:1',
        '-p:UseSharedCompilation=false', '-p:NuGetAudit=false',
        ('-p:CustomAfterMicrosoftCommonTargets=' + (Join-Path $PSScriptRoot 'Log31.ExcludePrivateSettings.targets')))
    Invoke-IsolatedDotnet 'restore' (@('restore', $project, '--configfile', $NuGetConfig) + $common)
    Invoke-IsolatedDotnet 'build' (@('build', $project, '-c', 'Release', '--no-restore') + $common)
    # Remove a stale result file from consideration without deleting any previous evidence.
    $trxName = 'log31-' + [Guid]::NewGuid().ToString('N') + '.trx'
    Invoke-IsolatedDotnet 'test' (@('test', $project, '-c', 'Release', '--no-build', '--no-restore',
        '--filter', 'Category=Log31PostgreSql', '--logger', ('trx;LogFileName=' + $trxName),
        '--results-directory', $ResultsDirectory) + $common) $true
    [xml]$trx = [IO.File]::ReadAllText((Join-Path $ResultsDirectory $trxName))
    $results = @($trx.TestRun.Results.UnitTestResult)
    $expected = 0
    foreach ($file in (Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'Logistics.IntegrationTests/Trips') -Filter '*Tests.cs' -File)) {
        $source = [IO.File]::ReadAllText($file.FullName)
        $expected += [regex]::Matches($source, '\[Log31Fact\]').Count
        # The Category trait belongs to every method of this partial class,
        # including LOG-34's five InlineData cases, which do not use Log31Fact.
        if ($source -match '\bpartial class TripExecutionPostgreSqlTests\b') {
            $theories = [regex]::Matches($source, '\[Theory\](?<attributes>(?:\s*\[[^\]]+\])*)\s*public\b')
            if ($theories.Count -ne [regex]::Matches($source, '\[Theory\]').Count) {
                throw "Unrecognized LOG-31 theory declaration in $($file.Name)."
            }
            foreach ($theory in $theories) {
                $attributes = $theory.Groups['attributes'].Value
                $cases = [regex]::Matches($attributes, '\[InlineData\(').Count
                if ($cases -lt 1 -or $attributes -match '\[(?:MemberData|ClassData)\b') {
                    throw "LOG-31 case inventory requires explicit InlineData in $($file.Name)."
                }
                $expected += $cases
            }
        }
    }
    if ($expected -lt 1 -or $results.Count -ne $expected -or @($results | Where-Object { $_.outcome -ne 'Passed' }).Count -ne 0) {
        throw "LOG-31 opt-in did not execute every regression: expected=$expected, results=$($results.Count). Skips are failures in this job."
    }
    $target = if ($NativeDataDirectory) { "127.0.0.1:55433/test_log31_execution as log31_test, data_directory=$NativeDataDirectory" } else { '127.0.0.1:55431/test_log31_execution as log31_test (server port 5432)' }
    $summary = "Verified target $target before schema reset; $expected/$expected LOG-31 cases passed, none skipped."
    [IO.File]::WriteAllText((Join-Path $ResultsDirectory 'verified-summary.txt'), $summary)
    Write-Output $summary
} finally {
    # Only the unique profile created by this invocation; never remove a caller's cache/results/artifacts.
    $resolved = [IO.Path]::GetFullPath($taskProfile)
    if (!$resolved.StartsWith($temporaryRoot, [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($resolved) -notmatch '^log31-ci-[a-f0-9]{32}$') { throw 'Refusing unsafe profile cleanup.' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
