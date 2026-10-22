param([Parameter(Mandatory)][string]$ResultsDirectory, [string]$Configuration = 'Release', [string]$ArtifactsDirectory)

# Preserve the old entry point while using the single current database preparation path.
& (Join-Path $PSScriptRoot 'Run-Log23Tests.ps1') @PSBoundParameters
exit $LASTEXITCODE
