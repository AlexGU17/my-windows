param(
    [string]$Commit = $env:GITHUB_SHA,
    [string]$RunId = $env:GITHUB_RUN_ID,
    [string]$AppVersion = "0.1.0",
    [switch]$RequireSignature,
    [string]$TimestampServer = "http://timestamp.digicert.com"
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$appRoot = Join-Path $repoRoot "app"
$outRoot = Join-Path $appRoot "out"
$publishDir = Join-Path $outRoot "publish"
$prereqDir = Join-Path $outRoot "prereq"
$packageDir = Join-Path $outRoot "package"
$setupScript = Join-Path $PSScriptRoot "setup.iss"
$runtimeName = "ndp481.exe"
$runtimePath = Join-Path $prereqDir $runtimeName
$runtimeUri = "https://go.microsoft.com/fwlink/?linkid=2203305"

function Write-Info([string]$Message) {
    Write-Host "[CodeStudio package] $Message"
}

function Find-InnoCompiler {
    $pf86 = [Environment]::GetEnvironmentVariable("ProgramFiles(x86)")
    $candidates = @(
        (Join-Path $pf86 "Inno Setup 6\ISCC.exe"),
        (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe")
    ) | Where-Object { $_ -and (Test-Path $_) }
    $compilerPath = $candidates | Select-Object -First 1
    if ($compilerPath) { return [string]$compilerPath }

    if (Get-Command choco -ErrorAction SilentlyContinue) {
        Write-Info "Inno Setup 6 not found; installing the build tool with Chocolatey."
        & choco install innosetup --yes --no-progress | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Chocolatey could not install Inno Setup (exit $LASTEXITCODE)." }
    }

    $pf86 = [Environment]::GetEnvironmentVariable("ProgramFiles(x86)")
    $candidates = @(
        (Join-Path $pf86 "Inno Setup 6\ISCC.exe"),
        (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe")
    ) | Where-Object { $_ -and (Test-Path $_) }
    $compilerPath = $candidates | Select-Object -First 1
    if (-not $compilerPath) { throw "Inno Setup 6 compiler (ISCC.exe) was not found." }
    return [string]$compilerPath
}

foreach ($dir in @($outRoot, $publishDir, $prereqDir, $packageDir)) {
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
}

Write-Info "Publishing WPF application."
if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
New-Item -ItemType Directory -Path $publishDir -Force | Out-Null
$studioProject = Join-Path $appRoot "src\HOrchestra.Studio\HOrchestra.Studio.csproj"
& dotnet publish $studioProject -c Release -o $publishDir --no-restore
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)." }

# The agent runner is a project reference, but explicitly copy outputs if SDK publish omitted them.
$releaseDir = Join-Path $outRoot "Release"
foreach ($name in @("HOrchestra.Agent.exe", "HOrchestra.Core.dll", "HOrchestra.Hods.dll")) {
    $target = Join-Path $publishDir $name
    if (-not (Test-Path $target)) {
        $source = Join-Path $releaseDir $name
        if (Test-Path $source) { Copy-Item $source $target -Force }
    }
}

$required = @(
    "HOrchestra.CodeStudio.exe",
    "HOrchestra.Agent.exe",
    "HOrchestra.Core.dll",
    "HOrchestra.Hods.dll"
)
foreach ($name in $required) {
    if (-not (Test-Path (Join-Path $publishDir $name))) {
        throw "Published application is incomplete; missing $name."
    }
}


$signingCertificate = $null
$signing = [ordered]@{
    status = "UNSIGNED"
    signer_subject = $null
    signer_thumbprint = $null
    timestamp_server = $TimestampServer
    signed_files = @()
}
$certificateBase64 = [Environment]::GetEnvironmentVariable("WINDOWS_CODESIGN_CERT_BASE64")
$certificatePassword = [Environment]::GetEnvironmentVariable("WINDOWS_CODESIGN_CERT_PASSWORD")
if (-not [string]::IsNullOrWhiteSpace($certificateBase64)) {
    Write-Info "Importing the configured product code-signing certificate."
    try {
        $certificateBytes = [Convert]::FromBase64String($certificateBase64)
        $signingCertificate = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new(
            $certificateBytes,
            $certificatePassword,
            [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet
        )
    }
    catch {
        throw "The product signing certificate could not be imported. Check WINDOWS_CODESIGN_CERT_BASE64 and WINDOWS_CODESIGN_CERT_PASSWORD. $($_.Exception.Message)"
    }

    if (-not $signingCertificate.HasPrivateKey) {
        throw "The configured product signing certificate has no private key."
    }
    $now = Get-Date
    if ($signingCertificate.NotBefore -gt $now -or $signingCertificate.NotAfter -le $now) {
        throw "The product signing certificate is not currently valid."
    }
    $ekuExtension = $signingCertificate.Extensions | Where-Object { $_.Oid.Value -eq "2.5.29.37" } | Select-Object -First 1
    if (-not $ekuExtension) {
        throw "The product signing certificate does not declare an Enhanced Key Usage."
    }
    $eku = [System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]$ekuExtension
    $codeSigningEku = @($eku.EnhancedKeyUsages | Where-Object { $_.Value -eq "1.3.6.1.5.5.7.3.3" })
    if ($codeSigningEku.Count -eq 0) {
        throw "The configured certificate does not contain the Code Signing EKU."
    }

    $signingTargets = @(Get-ChildItem -Path $publishDir -File -Recurse | Where-Object { $_.Extension -in @(".exe", ".dll") })
    if ($signingTargets.Count -eq 0) {
        throw "No published EXE/DLL files were found to sign."
    }
    foreach ($target in $signingTargets) {
        Write-Info "Signing published binary $($target.Name)."
        $signed = Set-AuthenticodeSignature -FilePath $target.FullName -Certificate $signingCertificate -HashAlgorithm SHA256 -TimestampServer $TimestampServer -ErrorAction Stop
        if ($signed.Status -ne "Valid") {
            throw "Signing failed for $($target.Name): $($signed.Status) $($signed.StatusMessage)"
        }
        $verified = Get-AuthenticodeSignature -FilePath $target.FullName
        if ($verified.Status -ne "Valid") {
            throw "Authenticode verification failed for $($target.Name): $($verified.Status)."
        }
        $signing.signed_files += $target.Name
    }
    $signing.status = "BINARIES_SIGNED"
    $signing.signer_subject = $signingCertificate.Subject
    $signing.signer_thumbprint = $signingCertificate.Thumbprint
}
elseif ($RequireSignature) {
    throw "Release Gate requires a product signing certificate. Configure repository secrets WINDOWS_CODESIGN_CERT_BASE64 and WINDOWS_CODESIGN_CERT_PASSWORD."
}
else {
    Write-Info "WARNING: no product signing certificate configured; this is a development/unsigned package."
}

Write-Info "Downloading the official .NET Framework 4.8.1 offline installer."
if (Test-Path $runtimePath) { Remove-Item $runtimePath -Force }
Invoke-WebRequest -Uri $runtimeUri -OutFile $runtimePath -UseBasicParsing
if (-not (Test-Path $runtimePath) -or (Get-Item $runtimePath).Length -lt 20MB) {
    throw "Downloaded .NET Framework offline installer is missing or unexpectedly small."
}
$signature = Get-AuthenticodeSignature -FilePath $runtimePath
if ($signature.Status -ne "Valid") {
    throw "The .NET Framework prerequisite signature is not valid: $($signature.Status)."
}
if ($signature.SignerCertificate.Subject -notmatch "Microsoft Corporation") {
    throw "The .NET Framework prerequisite signer is not Microsoft Corporation: $($signature.SignerCertificate.Subject)."
}

$compiler = Find-InnoCompiler
Write-Info "Compiling installer with $compiler."
if (Test-Path $packageDir) {
    Get-ChildItem $packageDir -Force | Remove-Item -Recurse -Force
}
if ($AppVersion -ne "0.1.0") {
    throw "AppVersion must match the fixed installer metadata version in setup.iss (0.1.0)."
}
if (-not $Commit) { $Commit = "unknown" }
if (-not $RunId) { $RunId = "manual" }
# setup.iss uses paths relative to app/installer; avoid passing absolute Windows paths to ISPP.
Push-Location $PSScriptRoot
try {
    & $compiler "setup.iss"
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed (exit $LASTEXITCODE)." }
}
finally { Pop-Location }

$installer = Get-ChildItem $packageDir -Filter "H-Orchestra-Code-Studio-*-x64.exe" -File | Select-Object -First 1
if (-not $installer) { throw "Inno Setup did not produce an installer in $packageDir." }

if ($signingCertificate) {
    Write-Info "Signing and verifying the product installer."
    $installerSignature = Set-AuthenticodeSignature -FilePath $installer.FullName -Certificate $signingCertificate -HashAlgorithm SHA256 -TimestampServer $TimestampServer -ErrorAction Stop
    if ($installerSignature.Status -ne "Valid") {
        throw "Product installer signing failed: $($installerSignature.Status) $($installerSignature.StatusMessage)"
    }
    $verifiedInstaller = Get-AuthenticodeSignature -FilePath $installer.FullName
    if ($verifiedInstaller.Status -ne "Valid") {
        throw "Product installer Authenticode verification failed: $($verifiedInstaller.Status)."
    }
    if ($verifiedInstaller.SignerCertificate.Thumbprint -ne $signingCertificate.Thumbprint) {
        throw "Product installer signer thumbprint does not match the configured certificate."
    }
    $signing.signed_files += $installer.Name
    $signing.status = "VALID"
}
elseif ($RequireSignature) {
    throw "Release Gate cannot continue with an unsigned product installer."
}


$manifest = [ordered]@{
    product = "H-Orchestra Code Studio"
    app_version = $AppVersion
    architecture = "x64"
    target_os = "Windows 10 20H2+ / Windows 11 x64"
    commit = $Commit
    run_id = $RunId
    created_utc = [DateTime]::UtcNow.ToString("o")
    installer = [ordered]@{
        filename = $installer.Name
        sha256 = (Get-FileHash $installer.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        bytes = $installer.Length
        authenticode = $signing.status
    }
    signing = $signing
    prerequisite = [ordered]@{
        name = ".NET Framework 4.8.1 offline installer"
        filename = $runtimeName
        sha256 = (Get-FileHash $runtimePath -Algorithm SHA256).Hash.ToLowerInvariant()
        signer = $signature.SignerCertificate.Subject
        signature_status = $signature.Status.ToString()
    }
    published_files = @(Get-ChildItem $publishDir -File -Recurse | ForEach-Object {
        [ordered]@{
            path = $_.FullName.Substring($publishDir.Length).TrimStart('\')
            sha256 = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    })
}
$manifestPath = Join-Path $packageDir "manifest.json"
$manifest | ConvertTo-Json -Depth 8 | Set-Content -Path $manifestPath -Encoding UTF8
Write-Info "Package complete: $($installer.FullName)"
Write-Info "SHA-256: $($manifest.installer.sha256)"
Write-Info "Product Authenticode: $($manifest.signing.status)"
