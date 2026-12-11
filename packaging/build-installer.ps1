param(
    [string]$Version = "0.1.0-beta",
    [switch]$SkipInstaller,
    [switch]$SkipPortableZip,
    [string]$SignCertPath = $env:WINDOWS_SIGN_CERT_PATH,
    [string]$SignCertPassword = $env:WINDOWS_SIGN_CERT_PASSWORD,
    [string]$TimestampUrl = "http://timestamp.digicert.com"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$publishDir = Join-Path $root "artifacts\publish\win-x64"
$releaseDir = Join-Path $root "artifacts\release"
$installerDir = Join-Path $root "artifacts\installer"
$dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) { $dotnet = "dotnet" }

function Invoke-CodeSign {
    param([string]$FilePath)
    if ([string]::IsNullOrWhiteSpace($SignCertPath) -or -not (Test-Path $SignCertPath)) { return }
    $signtool = Get-Command signtool.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source
    if (-not $signtool) {
        $signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
            Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
    }
    if (-not $signtool) {
        Write-Warning "SignCertPath was provided, but signtool.exe was not found. Skipping signing for $FilePath."
        return
    }
    Write-Host "==> Signing $(Split-Path -Leaf $FilePath)..." -ForegroundColor Cyan
    $args = @("sign", "/fd", "SHA256", "/f", $SignCertPath, "/tr", $TimestampUrl, "/td", "SHA256")
    if (-not [string]::IsNullOrWhiteSpace($SignCertPassword)) {
        $args += @("/p", $SignCertPassword)
    }
    $args += $FilePath
    & $signtool @args
    if ($LASTEXITCODE -ne 0) { throw "signtool failed for $FilePath with exit code $LASTEXITCODE" }
}

Write-Host "==> Publishing Sout.App (self-contained win-x64, v$Version)..." -ForegroundColor Cyan
if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null

& $dotnet publish (Join-Path $root "src\Sout.App\Sout.App.csproj") `
    -c Release -r win-x64 --self-contained true `
    -p:Version=$Version `
    -p:PublishReadyToRun=true `
    -o $publishDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "==> Publishing Sout.CLI into the same folder..." -ForegroundColor Cyan
& $dotnet publish (Join-Path $root "src\Sout.CLI\Sout.CLI.csproj") `
    -c Release -r win-x64 --self-contained false `
    -p:Version=$Version `
    -o $publishDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# Sign main executables before packaging if a code-signing certificate was provided
Invoke-CodeSign (Join-Path $publishDir "Sout.exe")
Invoke-CodeSign (Join-Path $publishDir "sout-cli.exe")

Write-Host "==> Published self-contained build to: $publishDir" -ForegroundColor Green

$artifacts = New-Object System.Collections.Generic.List[string]

if (-not $SkipPortableZip) {
    $zipPath = Join-Path $releaseDir "Sout-$Version-win-x64-portable.zip"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Write-Host "==> Creating portable archive: $(Split-Path -Leaf $zipPath)..." -ForegroundColor Cyan
    Compress-Archive -Path (Join-Path $publishDir "*") -DestinationPath $zipPath -CompressionLevel Optimal
    $artifacts.Add($zipPath)
}

if (-not $SkipInstaller) {
    $isccCandidates = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "${env:ProgramFiles}\Inno Setup 6\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    )
    $iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1

    if (-not $iscc) {
        Write-Warning "Inno Setup 6 (ISCC.exe) not found. Skipping Sout-Setup-$Version.exe compilation."
    } else {
        Write-Host "==> Compiling Sout-Setup-$Version.exe with Inno Setup..." -ForegroundColor Cyan
        & $iscc "/DMyAppVersion=$Version" (Join-Path $PSScriptRoot "Sout.iss")
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

        $setupSrc = Join-Path $installerDir "Sout-Setup-$Version.exe"
        $setupDst = Join-Path $releaseDir "Sout-Setup-$Version.exe"
        Copy-Item $setupSrc $setupDst -Force
        Invoke-CodeSign $setupDst
        $artifacts.Add($setupDst)
        Write-Host "==> Installer ready: $setupDst" -ForegroundColor Green
    }
}

if ($artifacts.Count -gt 0) {
    $checksumsPath = Join-Path $releaseDir "checksums.txt"
    $lines = foreach ($file in $artifacts) {
        $hash = (Get-FileHash -Path $file -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $(Split-Path -Leaf $file)"
    }
    Set-Content -Path $checksumsPath -Value $lines -Encoding ascii
    Write-Host "==> Wrote SHA-256 checksums: $checksumsPath" -ForegroundColor Green
}
