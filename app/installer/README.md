# H-Orchestra Code Studio installer (Windows x64)

## Supported OS and runtime

- Windows 10 version 20H2 or later, x64.
- Windows 11 x64, version 21H2 or later.
- .NET Framework 4.8.1 or later.

The setup embeds Microsoft's .NET Framework 4.8.1 offline redistributable. It checks the .NET Framework Release registry value and installs the prerequisite only when required. If Windows reports that a restart is required, setup stops and asks the user to restart and run setup again.

Microsoft's current support table lists .NET Framework 4.8.1 for Windows 10 20H2, 21H1, 21H2, 22H2 and Windows 11 21H2 or later. The installer minimum is Windows 10 build 19042 (20H2).

## Build package

Run on Windows with the .NET SDK, network access and permission to install Inno Setup 6 if it is not already present:

    .\app\installer\package.ps1 -Commit "local" -RunId "manual"

The package step publishes the WPF app, ensures the Local Agent executable and Core/HODS assemblies are present, downloads the official .NET Framework 4.8.1 offline installer, validates its Authenticode signature and Microsoft publisher, compiles the Inno Setup installer, and writes a SHA-256 manifest.

Expected output: app/out/package/H-Orchestra-Code-Studio-0.1.0-x64.exe.

## Install, update and uninstall verification

The CI E2E script installs to a temporary custom path, runs the installed WPF self-test, installs over the same path to exercise an in-place update, checks that user data survives, then uninstalls and verifies that the application is removed while user data remains.

    .\app\installer\test-install.ps1

Logs and the summary report are written to app/out/report/.

## Signing and data retention

The generated product installer is not Authenticode-signed because no H-Orchestra product signing certificate was provided. The bundled Microsoft runtime is signature-verified before packaging. The manifest contains SHA-256 hashes. User application data in %LOCALAPPDATA%\H-Orchestra\CodeStudio is intentionally not removed by the uninstaller.


## Authenticode signing and Release Gate

A release package must be signed with an organization-controlled code-signing certificate (PFX with its private key and Code Signing EKU). Do not commit the PFX or its password.

Configure the following repository Actions secrets:

- WINDOWS_CODESIGN_CERT_BASE64: Base64 of the complete PFX file.
- WINDOWS_CODESIGN_CERT_PASSWORD: PFX password.

Example with GitHub CLI, run locally in a trusted workstation and not in CI logs:

    [Convert]::ToBase64String([IO.File]::ReadAllBytes(".\publisher-code-signing.pfx")) | gh secret set WINDOWS_CODESIGN_CERT_BASE64
    gh secret set WINDOWS_CODESIGN_CERT_PASSWORD

The packaging script validates the certificate validity period and Code Signing EKU, signs the published EXE/DLL files and final installer with SHA-256, requests an RFC 3161 timestamp, and verifies each Authenticode signature before writing the manifest. The manifest records the signing state, publisher subject, certificate thumbprint and signed filenames; it never includes the PFX or password.

Normal push builds remain developer builds when no signing secret is configured and explicitly report UNSIGNED. To run the strict release check, start Actions -> Code Studio -> Run workflow and set release_gate = true. That run fails closed when signing credentials are missing, signing or timestamping fails, or independent Authenticode verification does not return Valid.
