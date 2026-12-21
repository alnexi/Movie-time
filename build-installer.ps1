# ==============================================================================
# River — Automated All-in-One Installer Build Script
# Generates self-contained River-Setup-x64.exe and deploys to Desktop
# ==============================================================================

[CmdletBinding()]
param(
    [switch]$SkipAppPublish = $false,
    [string]$ProductVersion = '',
    [string]$SourceCommit = '',
    [string]$ArtifactDirectory = '',
    [string]$ArtifactFileName = ''
)

$ErrorActionPreference = 'Stop'
$sw = [System.Diagnostics.Stopwatch]::StartNew()

Write-Host '======================================================================' -ForegroundColor Cyan
Write-Host ' River — Building Premium All-in-One Installer (River-Setup-x64.exe)' -ForegroundColor Cyan
Write-Host '======================================================================' -ForegroundColor Cyan

$scriptRoot = $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($scriptRoot)) {
    $scriptRoot = (Get-Location).Path
}

$appProject = Join-Path $scriptRoot 'src\MovieTime.App\MovieTime.App.csproj'
$installerProject = Join-Path $scriptRoot 'src\MovieTime.Installer\MovieTime.Installer.csproj'
$appPublishDir = Join-Path $scriptRoot 'bin\publish_app'
$installerPublishDir = Join-Path $scriptRoot 'bin\publish_installer'
$payloadZip = Join-Path $scriptRoot 'src\MovieTime.Installer\RiverPayload.zip'

$desktopDir = Join-Path $env:USERPROFILE 'Desktop\River Installer'
$finalInstallerPath = Join-Path $desktopDir 'River-Setup-x64.exe'
$versionProperties = @()

if (-not [string]::IsNullOrWhiteSpace($ProductVersion)) {
    if ($ProductVersion -notmatch '^\d+\.\d+\.\d+(-(beta|rc)\.\d+)?$') {
        throw "ProductVersion must use River's MAJOR.MINOR.PATCH, MAJOR.MINOR.PATCH-beta.N, or MAJOR.MINOR.PATCH-rc.N format; got '$ProductVersion'."
    }

    $numericVersion = $ProductVersion.Split('-')[0]
    $informationalVersion = $ProductVersion
    if (-not [string]::IsNullOrWhiteSpace($SourceCommit)) {
        if ($SourceCommit -notmatch '^[0-9a-fA-F]{40}$') {
            throw 'SourceCommit must be a full 40-character Git commit hash.'
        }
        $informationalVersion = "$ProductVersion+source.$SourceCommit"
    }

    $versionProperties = @(
        "-p:Version=$ProductVersion",
        "-p:AssemblyVersion=$numericVersion.0",
        "-p:FileVersion=$numericVersion.0",
        "-p:InformationalVersion=$informationalVersion",
        '-p:IncludeSourceRevisionInInformationalVersion=false'
    )
} elseif (-not [string]::IsNullOrWhiteSpace($SourceCommit)) {
    throw 'SourceCommit can only be supplied together with ProductVersion.'
}

if ([string]::IsNullOrWhiteSpace($ArtifactDirectory) -xor [string]::IsNullOrWhiteSpace($ArtifactFileName)) {
    throw 'ArtifactDirectory and ArtifactFileName must be supplied together.'
}
if (-not [string]::IsNullOrWhiteSpace($ArtifactFileName) -and
    ([System.IO.Path]::GetFileName($ArtifactFileName) -ne $ArtifactFileName -or
     [System.IO.Path]::GetExtension($ArtifactFileName) -ne '.exe')) {
    throw 'ArtifactFileName must be a plain .exe filename.'
}

# 1. Publish River App (Self-Contained win-x64)
if (-not $SkipAppPublish -or -not (Test-Path $appPublishDir)) {
    Write-Host ''
    Write-Host '[Step 1/5] Publishing River App (Self-Contained win-x64 Release)...' -ForegroundColor Yellow
    if (Test-Path $appPublishDir) {
        Remove-Item -Recurse -Force $appPublishDir -ErrorAction SilentlyContinue
    }

    $appPublishArguments = @(
        $appProject,
        '-c', 'Release',
        '-r', 'win-x64',
        '--self-contained', 'true',
        '-p:Platform=x64'
    ) + $versionProperties + @('-o', $appPublishDir)
    & dotnet publish @appPublishArguments
    if ($LASTEXITCODE -ne 0) {
        Write-Error 'Failed to publish MovieTime.App'
        exit 1
    }
} else {
    Write-Host ''
    Write-Host "[Step 1/5] Skipping River App publish (using existing $appPublishDir)..." -ForegroundColor Yellow
}

if (-not [string]::IsNullOrWhiteSpace($ProductVersion)) {
    $appExecutable = Join-Path $appPublishDir 'MovieTime.App.exe'
    if (-not (Test-Path $appExecutable)) {
        Write-Error "Expected app binary not found at $appExecutable"
        exit 1
    }

    $expectedInformationalVersion = $ProductVersion
    if (-not [string]::IsNullOrWhiteSpace($SourceCommit)) {
        $expectedInformationalVersion = "$ProductVersion+source.$SourceCommit"
    }
    $appProductVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($appExecutable).ProductVersion
    if ($appProductVersion -ne $expectedInformationalVersion) {
        Write-Error "App version metadata mismatch. Expected '$expectedInformationalVersion', found '$appProductVersion'."
        exit 1
    }
    Write-Host "App version metadata verified: $appProductVersion" -ForegroundColor Green
}

# 2. Package App Payload into RiverPayload.zip
Write-Host ''
Write-Host '[Step 2/5] Compressing payload archive into RiverPayload.zip...' -ForegroundColor Yellow
if (Test-Path $payloadZip) {
    Remove-Item -Force $payloadZip -ErrorAction SilentlyContinue
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $appPublishDir,
    $payloadZip,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false
)

$payloadItem = Get-Item $payloadZip
$zipSizeMb = [math]::Round(($payloadItem.Length / 1048576), 2)
Write-Host "Payload archive created: $payloadZip" -ForegroundColor Green
Write-Host "Payload size: $zipSizeMb MB" -ForegroundColor Green

# 3. Publish MovieTime.Installer as a Single-File Self-Contained Executable
Write-Host ''
Write-Host '[Step 3/5] Publishing River-Setup-x64.exe (Single-File Self-Contained)...' -ForegroundColor Yellow
if (Test-Path $installerPublishDir) {
    Remove-Item -Recurse -Force $installerPublishDir -ErrorAction SilentlyContinue
}

$installerPublishArguments = @(
    $installerProject,
    '-c', 'Release',
    '-r', 'win-x64',
    '--self-contained', 'true',
    '-p:Platform=x64',
    '-p:PublishSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:EnableCompressionInSingleFile=true'
) + $versionProperties + @('-o', $installerPublishDir)
& dotnet publish @installerPublishArguments
if ($LASTEXITCODE -ne 0) {
    Write-Error 'Failed to publish MovieTime.Installer'
    exit 1
}

$generatedExe = Join-Path $installerPublishDir 'River-Setup-x64.exe'
if (-not (Test-Path $generatedExe)) {
    Write-Error "Expected installer binary not found at $generatedExe"
    exit 1
}

if (-not [string]::IsNullOrWhiteSpace($ProductVersion)) {
    $installerProductVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($generatedExe).ProductVersion
    if ($installerProductVersion -ne $expectedInformationalVersion) {
        Write-Error "Installer version metadata mismatch. Expected '$expectedInformationalVersion', found '$installerProductVersion'."
        exit 1
    }
    Write-Host "Installer version metadata verified: $installerProductVersion" -ForegroundColor Green
}

$exeItem = Get-Item $generatedExe
$exeSizeMb = [math]::Round(($exeItem.Length / 1048576), 2)
Write-Host "Installer binary compiled successfully: $generatedExe" -ForegroundColor Green
Write-Host "Installer size: $exeSizeMb MB" -ForegroundColor Green

# 4. Deploy Final Installer to User Desktop
Write-Host ''
Write-Host '[Step 4/5] Deploying final installer to Desktop...' -ForegroundColor Yellow
if (-not (Test-Path $desktopDir)) {
    New-Item -ItemType Directory -Path $desktopDir -Force | Out-Null
    Write-Host "Created output directory: $desktopDir" -ForegroundColor Green
}

Copy-Item -Path $generatedExe -Destination $finalInstallerPath -Force
Write-Host "Copied to: $finalInstallerPath" -ForegroundColor Green

# 5. Verify Output and Compute Checksums
Write-Host ''
Write-Host '[Step 5/5] Verifying final output file and integrity...' -ForegroundColor Yellow
if (-not (Test-Path $finalInstallerPath)) {
    Write-Error "Validation failed: Final installer file does not exist at $finalInstallerPath"
    exit 1
}

$destItem = Get-Item $finalInstallerPath
if ($destItem.Length -le 0) {
    Write-Error 'Validation failed: Final installer file size is 0 bytes.'
    exit 1
}

$sourceHash = (Get-FileHash -Path $generatedExe -Algorithm SHA256).Hash
$destHash = (Get-FileHash -Path $finalInstallerPath -Algorithm SHA256).Hash

if ($sourceHash -ne $destHash) {
    Write-Error 'Validation failed: SHA256 checksum mismatch between build output and Desktop deploy.'
    exit 1
}

# Generate companion SHA-256 checksum assets required for verified GitHub auto-updates
$checksumLine = "$($destHash.ToLowerInvariant())  River-Setup-x64.exe"
$publishChecksumPath = Join-Path $installerPublishDir 'River-Setup-x64.exe.sha256'
$finalChecksumPath = Join-Path $desktopDir 'River-Setup-x64.exe.sha256'
[System.IO.File]::WriteAllText($publishChecksumPath, "$checksumLine`n", [System.Text.UTF8Encoding]::new($false))
[System.IO.File]::WriteAllText($finalChecksumPath, "$checksumLine`n", [System.Text.UTF8Encoding]::new($false))

$artifactPath = $null
$artifactChecksumPath = $null
$artifactHash = $null
$artifactSizeMb = $null
if (-not [string]::IsNullOrWhiteSpace($ArtifactDirectory)) {
    if (-not (Test-Path $ArtifactDirectory)) {
        New-Item -ItemType Directory -Path $ArtifactDirectory -Force | Out-Null
    }

    $artifactPath = Join-Path $ArtifactDirectory $ArtifactFileName
    $artifactChecksumPath = "$artifactPath.sha256"
    Copy-Item -Path $generatedExe -Destination $artifactPath -Force

    $artifactItem = Get-Item $artifactPath
    $artifactHash = (Get-FileHash -Path $artifactPath -Algorithm SHA256).Hash
    if ($artifactItem.Length -le 0 -or $artifactHash -ne $sourceHash) {
        Write-Error 'Validation failed: Release artifact is empty or its SHA-256 does not match the generated installer.'
        exit 1
    }

    $artifactChecksumLine = "$($artifactHash.ToLowerInvariant())  $ArtifactFileName"
    [System.IO.File]::WriteAllText($artifactChecksumPath, "$artifactChecksumLine`n", [System.Text.UTF8Encoding]::new($false))
    $artifactSizeMb = [math]::Round(($artifactItem.Length / 1048576), 2)
    Write-Host "Release artifact created: $artifactPath" -ForegroundColor Green
    Write-Host "Release artifact SHA-256: $artifactHash" -ForegroundColor Green
}

$sw.Stop()

$destSizeMb = [math]::Round(($destItem.Length / 1048576), 2)
$elapsedSec = [math]::Round($sw.Elapsed.TotalSeconds, 1)

Write-Host ''
Write-Host '======================================================================' -ForegroundColor Green
Write-Host ' RIVER INSTALLER BUILD COMPLETE!' -ForegroundColor Green
Write-Host '======================================================================' -ForegroundColor Green
Write-Host "Final File:     $finalInstallerPath" -ForegroundColor White
Write-Host "Checksum Asset: $finalChecksumPath" -ForegroundColor White
Write-Host "File Size:      $destSizeMb MB" -ForegroundColor White
Write-Host "SHA-256:        $destHash" -ForegroundColor White
if ($artifactPath) {
    Write-Host "Release Artifact:  $artifactPath" -ForegroundColor White
    Write-Host "Release Checksum:  $artifactChecksumPath" -ForegroundColor White
    Write-Host "Release File Size: $artifactSizeMb MB" -ForegroundColor White
    Write-Host "Release SHA-256:   $artifactHash" -ForegroundColor White
}
Write-Host "Build Time:     $elapsedSec seconds" -ForegroundColor White
Write-Host '======================================================================' -ForegroundColor Green
Write-Host ''
Write-Host 'Note: Upload BOTH River-Setup-x64.exe and River-Setup-x64.exe.sha256 when publishing a GitHub Release.' -ForegroundColor Cyan
