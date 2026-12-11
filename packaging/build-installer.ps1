param(
    [string]$Version = "0.1.0-beta",
    [ValidateSet("x64", "arm64", "all")]
    [string]$Runtime = "all",
    [switch]$SkipInstaller,
    [switch]$SkipPortableZip,
    [string]$SignCertPath = $env:WINDOWS_SIGN_CERT_PATH,
    [string]$SignCertPassword = $env:WINDOWS_SIGN_CERT_PASSWORD,
    [string]$TimestampUrl = "http://timestamp.digicert.com"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$releaseDir = Join-Path $root "artifacts\release"
$installerDir = Join-Path $root "artifacts\installer"
$dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) { $dotnet = "dotnet" }

$architectures = if ($Runtime -eq "all") { @("x64", "arm64") } else { @($Runtime) }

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
    $signArgs = @("sign", "/fd", "SHA256", "/f", $SignCertPath, "/tr", $TimestampUrl, "/td", "SHA256")
    if (-not [string]::IsNullOrWhiteSpace($SignCertPassword)) { $signArgs += @("/p", $SignCertPassword) }
    $signArgs += $FilePath
    & $signtool @signArgs
    if ($LASTEXITCODE -ne 0) { throw "signtool failed for $FilePath with exit code $LASTEXITCODE" }
}

function Find-Iscc {
    $candidates = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "${env:ProgramFiles}\Inno Setup 6\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    )
    return $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}

New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null
$artifacts = New-Object System.Collections.Generic.List[string]
$iscc = if ($SkipInstaller) { $null } else { Find-Iscc }
if (-not $SkipInstaller -and -not $iscc) {
    Write-Warning "Inno Setup 6 (ISCC.exe) not found. Skipping installer compilation."
}

foreach ($arch in $architectures) {
    $rid = "win-$arch"
    $publishDir = Join-Path $root "artifacts\publish\$rid"
    # The GGUF/llama.cpp runtime (transcribe.dll + ggml) is only built for x64.
    # ARM64 builds ship the sherpa-onnx ONNX engine instead and must not contain x64 DLLs.
    $ggufPayload = if ($arch -eq "x64") { "true" } else { "false" }

    Write-Host "==> Publishing Sout for $rid (self-contained, v$Version)..." -ForegroundColor Cyan
    if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }

    & $dotnet publish (Join-Path $root "src\Sout.App\Sout.App.csproj") `
        -c Release -r $rid --self-contained true `
        -p:Version=$Version `
        -p:PublishReadyToRun=true `
        -p:SoutBundleGgufRuntime=$ggufPayload `
        -o $publishDir
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    & $dotnet publish (Join-Path $root "src\Sout.CLI\Sout.CLI.csproj") `
        -c Release -r $rid --self-contained false `
        -p:Version=$Version `
        -p:SoutBundleGgufRuntime=$ggufPayload `
        -o $publishDir
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    Invoke-CodeSign (Join-Path $publishDir "Sout.exe")
    Invoke-CodeSign (Join-Path $publishDir "sout-cli.exe")

    Write-Host "==> Published $rid build to: $publishDir" -ForegroundColor Green

    if (-not $SkipPortableZip) {
        $zipPath = Join-Path $releaseDir "Sout-$Version-$rid-portable.zip"
        if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
        Write-Host "==> Creating portable archive: $(Split-Path -Leaf $zipPath)..." -ForegroundColor Cyan
        Compress-Archive -Path (Join-Path $publishDir "*") -DestinationPath $zipPath -CompressionLevel Optimal
        $artifacts.Add($zipPath)
    }

    if ($iscc) {
        Write-Host "==> Compiling installer for $arch..." -ForegroundColor Cyan
        & $iscc "/DMyAppVersion=$Version" "/DMyArch=$arch" "/DPublishDir=$publishDir" (Join-Path $PSScriptRoot "Sout.iss")
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

        $setupName = if ($arch -eq "arm64") { "Sout-Setup-$Version-arm64.exe" } else { "Sout-Setup-$Version.exe" }
        $setupSrc = Join-Path $installerDir $setupName
        $setupDst = Join-Path $releaseDir $setupName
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
