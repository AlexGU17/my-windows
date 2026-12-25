$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$appRoot = Join-Path (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path "app"
$outRoot = Join-Path $appRoot "out"
$packageDir = Join-Path $outRoot "package"
$reportDir = Join-Path $outRoot "report"
$installDir = Join-Path $env:RUNNER_TEMP "HOrchestra-CodeStudio-InstallTest"
$testOutput = Join-Path $env:RUNNER_TEMP "HOrchestra-CodeStudio-UiTest"
$sentinelName = "_installer_e2e_" + [Guid]::NewGuid().ToString("N") + ".txt"
$dataDir = Join-Path $env:LOCALAPPDATA "H-Orchestra\CodeStudio"
$sentinel = Join-Path $dataDir $sentinelName
$lines = [System.Collections.Generic.List[string]]::new()

New-Item -ItemType Directory -Path $reportDir -Force | Out-Null

function Add-Result([string]$Text) {
    $lines.Add($Text)
    Write-Host $Text
}

function Invoke-Setup([string]$SetupPath, [string]$LogPath, [string]$TargetDir) {
    $args = @(
        "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/SP-",
        ("/DIR=" + [char]34 + $TargetDir + [char]34),
        ("/LOG=" + [char]34 + $LogPath + [char]34)
    )
    $process = Start-Process -FilePath $SetupPath -ArgumentList $args -Wait -PassThru
    if ($process.ExitCode -ne 0) {
        throw "Setup failed with exit code $($process.ExitCode). Log: $LogPath"
    }
}

function Invoke-UiSelfTest([string]$Executable, [string]$Name) {
    $target = Join-Path $testOutput $Name
    if (Test-Path $target) { Remove-Item $target -Recurse -Force }
    New-Item -ItemType Directory -Path $target -Force | Out-Null
    $process = Start-Process -FilePath $Executable -ArgumentList @("--selftest", $target) -Wait -PassThru
    $report = Join-Path $target "selftest.txt"
    if ($process.ExitCode -ne 0) {
        if (Test-Path $report) {
            Copy-Item $report (Join-Path $reportDir ("installed-ui-" + $Name + "-failed.txt")) -Force
        }
        throw "Installed WPF self-test failed with exit code $($process.ExitCode)."
    }
    if (-not (Test-Path $report)) { throw "Installed WPF self-test did not emit $report." }
    $content = Get-Content $report -Raw -Encoding UTF8
    foreach ($required in @(
        "PASS WPF application startup",
        "PASS StudioHost initialization and SQLite migrations",
        "PASS Tasks/Plan workflow workbench controls",
        "PASS Diff/Approval, Code Review and Conflict workbench controls",
        "PASS main window layout and screenshot"
    )) {
        if ($content -notlike "*$required*") { throw "Installed self-test did not report: $required" }
    }
}

try {
    New-Item -ItemType Directory -Path $testOutput -Force | Out-Null
    $setup = Get-ChildItem $packageDir -Filter "H-Orchestra-Code-Studio-*-x64.exe" -File | Select-Object -First 1
    if (-not $setup) { throw "Packaged installer is missing in $packageDir." }

    $release = Get-ItemPropertyValue -LiteralPath "HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full" -Name Release
    if ([int]$release -lt 533320) {
        throw ".NET Framework 4.8.1 or later is required for this E2E job; registry Release=$release."
    }
    Add-Result "PASS .NET Framework 4.8.1 prerequisite present (Release=$release)"

    if (Test-Path $installDir) { Remove-Item $installDir -Recurse -Force }
    Invoke-Setup $setup.FullName (Join-Path $reportDir "install-first.log") $installDir
    $executable = Join-Path $installDir "HOrchestra.CodeStudio.exe"
    if (-not (Test-Path $executable)) { throw "Installed application executable was not found." }
    Add-Result "PASS fresh installation to a custom path"
    Invoke-UiSelfTest $executable "first-install"
    Add-Result "PASS installed WPF application launches and passes self-test"

    New-Item -ItemType Directory -Path $dataDir -Force | Out-Null
    Set-Content -Path $sentinel -Value "preserve-user-data" -Encoding UTF8
    Invoke-Setup $setup.FullName (Join-Path $reportDir "install-update.log") $installDir
    if (-not (Test-Path $sentinel) -or (Get-Content $sentinel -Raw -Encoding UTF8).Trim() -ne "preserve-user-data") {
        throw "User data sentinel was not preserved by update."
    }
    Add-Result "PASS in-place update preserves user data"
    Invoke-UiSelfTest $executable "after-update"
    Add-Result "PASS updated application launches and passes self-test"

    $uninstaller = Join-Path $installDir "unins000.exe"
    if (-not (Test-Path $uninstaller)) { throw "Inno Setup uninstaller was not installed." }
    $uninstallLog = Join-Path $reportDir "uninstall.log"
    $uninstallArgs = @("/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART",
        ("/LOG=" + [char]34 + $uninstallLog + [char]34))
    $process = Start-Process -FilePath $uninstaller -ArgumentList $uninstallArgs -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "Uninstaller failed with exit code $($process.ExitCode)." }
    if (Test-Path $executable) { throw "Application executable remains after uninstall." }
    if (-not (Test-Path $sentinel)) { throw "Uninstall removed user data; this is not permitted." }
    Add-Result "PASS uninstall removes application files and preserves user data"
    Add-Result "PASS install/update/uninstall E2E completed"
}
catch {
    Add-Result ("FAIL " + $_.Exception.Message)
    throw
}
finally {
    $lines | Set-Content -Path (Join-Path $reportDir "installer.txt") -Encoding UTF8
    if (Test-Path $sentinel) { Remove-Item $sentinel -Force }
    if (Test-Path $installDir) { Remove-Item $installDir -Recurse -Force -ErrorAction SilentlyContinue }
    if (Test-Path $testOutput) { Remove-Item $testOutput -Recurse -Force -ErrorAction SilentlyContinue }
}
