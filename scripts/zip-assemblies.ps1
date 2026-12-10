# Zips the content of $Source into $Destination.
# Don't use Compress-Archive: it produced archives with '\' as path separator, see https://github.com/SonarSource/sonar-scanner-msbuild/issues/2086
# The path separator is validated by ZipTest in Tests/SonarScanner.MSBuild.PackagingTest.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $True)]
    [string]$Source,
    [Parameter(Mandatory = $True)]
    [string]$Destination
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = "Stop"

# Prefer the Windows built-in bsdtar: GNU tar (e.g. from Git for Windows) can shadow it on PATH and doesn't support zip.
$Tar = if ($env:SystemRoot -and (Test-Path "$env:SystemRoot\System32\tar.exe")) { "$env:SystemRoot\System32\tar.exe" } else { "tar" }

Write-Host "Zipping '$Source' into '$Destination'"
& $Tar -c -a -C "$Source" --options "zip:compression-level=9" -f "$Destination" *
if ($LASTEXITCODE -ne 0) {
    throw "ERROR: Zipping '$Source' into '$Destination' FAILED with exit code $LASTEXITCODE."
}
