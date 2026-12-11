# Verifies the signatures of the packages in $Binaries with the Windows and NuGet tools.
# The content of the packages is validated by Tests/SonarScanner.MSBuild.PackagingTest.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $True)]
    [string]$Binaries,
    # The signing actions use the release certificates exactly when IS_RELEASE_BRANCH is true: non-PR builds of master and branch-*
    [switch]$Release
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression.FileSystem

$ReleaseSubject = 'CN="SonarSource US, Inc.", O="SonarSource US, Inc.", L=Austin, S=Texas, C=US'               # Azure Artifact Signing, release profile
$TestSubject = 'CN="SonarSource US, Inc.(TEST ONLY)", O="SonarSource US, Inc.", L=Austin, S=Texas, C=US'       # Azure Artifact Signing, test profile
# SHA256 of the DigiCert certificate that signs the NuGet package, valid until 2027-11-15.
# The digicert-sign action uses the ACTIVE certificate of DigiCert ONE: update this value when the certificate is renewed.
$NuGetFingerprint = "404ADA6248101C569ED40D7B6D621878F1A5DCF66D900368894CBAE6DCE10A29"

function Get-PackagePath([string]$Pattern) {
    $files = @(Get-ChildItem -Path (Join-Path $Binaries $Pattern) -File)
    if ($files.Count -ne 1) {
        throw "ERROR: Expected a single '$Pattern' in '$Binaries', found $($files.Count)."
    }
    return $files[0].FullName
}

# Returns the errors of the Sonar binaries inside the package. On PR builds, the TEST ONLY root isn't trusted: UnknownError is expected.
function Test-BinarySignatures([string]$Pattern, [int]$ExpectedCount) {
    $package = Get-PackagePath $Pattern
    $directory = Join-Path ([IO.Path]::GetTempPath()) ([IO.Path]::GetRandomFileName())
    try {
        [IO.Compression.ZipFile]::ExtractToDirectory($package, $directory)
        $binaryFiles = @(Get-ChildItem -Path $directory -Recurse -File -Include "Sonar*.dll", "Sonar*.exe")
        if ($binaryFiles.Count -ne $ExpectedCount) {
            "$(Split-Path $package -Leaf) should contain $ExpectedCount Sonar binaries, found $($binaryFiles.Count)"
        }
        $expectedSubject = if ($Release) { $ReleaseSubject } else { $TestSubject }
        $allowedStatus = if ($Release) { @("Valid") } else { @("Valid", "UnknownError") }
        foreach ($binaryFile in $binaryFiles) {
            $signature = Get-AuthenticodeSignature -FilePath $binaryFile.FullName
            $name = "$(Split-Path $package -Leaf)/$($binaryFile.FullName.Substring($directory.Length + 1).Replace("\", "/"))"
            $subject = if ($signature.SignerCertificate) { $signature.SignerCertificate.Subject } else { "<none>" }
            Write-Host "${name}: $($signature.Status), $subject"
            if ($allowedStatus -notcontains $signature.Status) {
                "${name}: status should be $($allowedStatus -join ' or '), but was $($signature.Status): $($signature.StatusMessage)"
            }
            elseif ($subject -ne $expectedSubject) {
                "${name}: signer should be '$expectedSubject', but was '$subject'"
            }
            elseif ($null -eq $signature.TimeStamperCertificate) {
                "${name}: signature should be timestamped"
            }
        }
    }
    finally {
        Remove-Item -Path $directory -Recurse -Force -ErrorAction SilentlyContinue
    }
}

$errors = @(
    Test-BinarySignatures "sonar-scanner-*-net.zip" 7               # 7x dll
    Test-BinarySignatures "sonar-scanner-*-net-framework.zip" 7     # 6x dll + 1x exe
    Test-BinarySignatures "NuGet\dotnet-sonarscanner.*.nupkg" 7     # 7x dll
)
if ($errors.Count -gt 0) {
    throw "ERROR: Invalid signatures:`n$($errors -join "`n")"
}

# Only release builds sign the NuGet package. 'verify' checks the content hash, the certificate chain and the signer fingerprint.
if ($Release) {
    $nuget = Get-PackagePath "NuGet\dotnet-sonarscanner.*.nupkg"
    & dotnet nuget verify --all --certificate-fingerprint $NuGetFingerprint $nuget
    if ($LASTEXITCODE -ne 0) {
        throw "ERROR: 'dotnet nuget verify' FAILED for '$nuget' with exit code $LASTEXITCODE."
    }
}
Write-Host "All signatures are valid."
