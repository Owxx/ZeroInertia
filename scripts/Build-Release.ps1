<#
.SYNOPSIS
    Builds, tests, publishes, stages, and checksums a Zero Inertia release package.
.DESCRIPTION
    Windows PowerShell 5.1+ compatible production release script for Zero Inertia.
    Runs a clean build, executes the test suite (unless -SkipTests is set),
    publishes the self-contained single-file executable, stages release artifacts
    under <OutputRoot>\ZeroInertia-v<Version>-<Runtime>, writes SHA256SUMS.txt,
    creates the release zip archive, and emits its .sha256 checksum.
#>
[CmdletBinding()]
param(
    [ValidateNotNullOrEmpty()]
    [string]$Configuration = "Release",

    [ValidateNotNullOrEmpty()]
    [string]$Runtime = "win-x64",

    [switch]$SkipTests,

    # Fail instead of skipping the installer when Inno Setup 6 is missing. Used by the GitHub build.
    [switch]$RequireInstaller,

    [ValidateNotNullOrEmpty()]
    [string]$OutputRoot = "dist"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

function Invoke-DotNetStep {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Label,

        [Parameter(Mandatory = $true)]
        [string[]]$Arguments,

        [Parameter(Mandatory = $true)]
        [string]$WorkingDirectory
    )

    Write-Host ""
    Write-Host "==> $Label" -ForegroundColor Cyan
    Write-Host ("    dotnet " + ($Arguments -join " ")) -ForegroundColor DarkGray

    Push-Location $WorkingDirectory
    try {
        & dotnet @Arguments
        $exitCode = $LASTEXITCODE
    }
    finally {
        Pop-Location
    }

    if ($exitCode -ne 0) {
        throw "$Label failed with exit code $exitCode."
    }
}

function Write-Utf8NoBom {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path,

        [Parameter(Mandatory = $true)]
        [string]$Content
    )

    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($Path, $Content, $utf8NoBom)
}

function Format-FileSize {
    param([long]$Bytes)

    if ($Bytes -ge 1MB) {
        return ("{0:N2} MB" -f ($Bytes / 1MB))
    }
    if ($Bytes -ge 1KB) {
        return ("{0:N1} KB" -f ($Bytes / 1KB))
    }
    return ("{0} B" -f $Bytes)
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$solutionPath = Join-Path $repoRoot "ZeroInertia.sln"
$csprojPath = Join-Path $repoRoot "SystemOptimizer\SystemOptimizer.csproj"

if (-not (Test-Path -LiteralPath $solutionPath)) {
    throw "Solution file not found at '$solutionPath'."
}
if (-not (Test-Path -LiteralPath $csprojPath)) {
    throw "Project file not found at '$csprojPath'."
}

# 1. Read <Version> from SystemOptimizer/SystemOptimizer.csproj
[xml]$csprojXml = Get-Content -LiteralPath $csprojPath -Raw
$versionNodes = $csprojXml.SelectNodes("/Project/PropertyGroup/Version")
$version = $null
if ($null -ne $versionNodes) {
    foreach ($node in $versionNodes) {
        $candidate = $node.InnerText.Trim()
        if (-not [string]::IsNullOrWhiteSpace($candidate)) {
            $version = $candidate
            break
        }
    }
}

if ([string]::IsNullOrWhiteSpace($version)) {
    throw "Missing or empty <Version> element in '$csprojPath'."
}

Write-Host "Zero Inertia Release Packager" -ForegroundColor Green
Write-Host "  Version       : v$version"
Write-Host "  Configuration : $Configuration"
Write-Host "  Runtime       : $Runtime"
Write-Host "  SkipTests     : $([bool]$SkipTests)"

# 2. Clean Release build
Invoke-DotNetStep -Label "Building solution ($Configuration, --no-incremental)" `
    -Arguments @("build", $solutionPath, "-c", $Configuration, "--no-incremental", "-nologo") `
    -WorkingDirectory $repoRoot

# 3. Automated test suite
if (-not $SkipTests) {
    Invoke-DotNetStep -Label "Running test suite ($Configuration, --no-build)" `
        -Arguments @("test", $solutionPath, "-c", $Configuration, "--no-build", "-nologo") `
        -WorkingDirectory $repoRoot
}
else {
    Write-Host ""
    Write-Host "==> Skipping test suite (-SkipTests specified)" -ForegroundColor Yellow
}

# 4. Self-contained single-file publish
Invoke-DotNetStep -Label "Publishing SystemOptimizer ($Configuration / $Runtime)" `
    -Arguments @("publish", $csprojPath, "-c", $Configuration, "-r", $Runtime, "-nologo") `
    -WorkingDirectory $repoRoot

$publishDir = Join-Path $repoRoot ("SystemOptimizer\bin\{0}\net8.0-windows\{1}\publish" -f $Configuration, $Runtime)
$publishedExe = Join-Path $publishDir "ZeroInertia.exe"
$publishedModule = Join-Path $publishDir "ZeroInertiaModule.psm1"
$readmePath = Join-Path $repoRoot "README.md"
$releaseNotesPath = Join-Path $repoRoot "RELEASE_NOTES.md"
$licensePath = Join-Path $repoRoot "LICENSE"
$securityPath = Join-Path $repoRoot "SECURITY.md"
$noticesPath = Join-Path $repoRoot "NOTICES.md"

if (-not (Test-Path -LiteralPath $publishedExe)) {
    throw "Published executable not found at '$publishedExe'."
}
if (-not (Test-Path -LiteralPath $publishedModule)) {
    throw "Published PowerShell module not found at '$publishedModule'."
}
if (-not (Test-Path -LiteralPath $readmePath)) {
    throw "README.md not found at '$readmePath'."
}

# 5. Stage clean self-contained release directory
$resolvedOutputRoot = if ([System.IO.Path]::IsPathRooted($OutputRoot)) {
    $OutputRoot
}
else {
    Join-Path $repoRoot $OutputRoot
}

$packageName = "ZeroInertia-v$version-$Runtime"
$stageDir = Join-Path $resolvedOutputRoot $packageName
$zipPath = Join-Path $resolvedOutputRoot "$packageName.zip"
$zipShaPath = Join-Path $resolvedOutputRoot "$packageName.zip.sha256"
$rootShaSumsPath = Join-Path $resolvedOutputRoot "SHA256SUMS.txt"

Write-Host ""
Write-Host "==> Staging self-contained release artifacts in '$stageDir'" -ForegroundColor Cyan

if (-not (Test-Path -LiteralPath $resolvedOutputRoot)) {
    New-Item -ItemType Directory -Path $resolvedOutputRoot -Force | Out-Null
}
if (Test-Path -LiteralPath $stageDir) {
    Remove-Item -LiteralPath $stageDir -Recurse -Force
}
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

Copy-Item -LiteralPath $publishedExe -Destination (Join-Path $stageDir "ZeroInertia.exe") -Force
Copy-Item -LiteralPath $publishedModule -Destination (Join-Path $stageDir "ZeroInertiaModule.psm1") -Force
Copy-Item -LiteralPath $readmePath -Destination (Join-Path $stageDir "README.md") -Force

if (Test-Path -LiteralPath $releaseNotesPath) {
    Copy-Item -LiteralPath $releaseNotesPath -Destination (Join-Path $stageDir "RELEASE_NOTES.md") -Force
}
if (Test-Path -LiteralPath $licensePath) {
    Copy-Item -LiteralPath $licensePath -Destination (Join-Path $stageDir "LICENSE") -Force
}
if (Test-Path -LiteralPath $securityPath) {
    Copy-Item -LiteralPath $securityPath -Destination (Join-Path $stageDir "SECURITY.md") -Force
}

# The license notices must travel with every package.
Copy-Item -LiteralPath $noticesPath -Destination (Join-Path $stageDir "NOTICES.md") -Force

# 6. Generate SHA256SUMS.txt covering every shipped file, and copy beside the zip
$shippedFiles = Get-ChildItem -LiteralPath $stageDir -File | Sort-Object -Property Name
$checksumLines = New-Object System.Collections.Generic.List[string]
$summaryRows = New-Object System.Collections.Generic.List[object]

foreach ($file in $shippedFiles) {
    $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksumLines.Add(("{0}  {1}" -f $hash, $file.Name))
    $summaryRows.Add([PSCustomObject]@{
        Artifact = $file.Name
        Size     = Format-FileSize -Bytes $file.Length
        Bytes    = $file.Length
        SHA256   = $hash
    })
}

$shaSumsContent = ($checksumLines -join "`n") + "`n"
$stageShaSumsPath = Join-Path $stageDir "SHA256SUMS.txt"
Write-Utf8NoBom -Path $stageShaSumsPath -Content $shaSumsContent
Copy-Item -LiteralPath $stageShaSumsPath -Destination $rootShaSumsPath -Force

# 7. Create self-contained release zip archive and its .sha256 checksum
Write-Host ""
Write-Host "==> Creating release archive '$zipPath'" -ForegroundColor Cyan

if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}

$filesToZip = Get-ChildItem -LiteralPath $stageDir -File | Sort-Object -Property Name | Select-Object -ExpandProperty FullName
Compress-Archive -LiteralPath $filesToZip -DestinationPath $zipPath -Force

$zipInfo = Get-Item -LiteralPath $zipPath
$zipHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Utf8NoBom -Path $zipShaPath -Content ("{0}  {1}`n" -f $zipHash, $zipInfo.Name)

$summaryRows.Add([PSCustomObject]@{
    Artifact = $zipInfo.Name
    Size     = Format-FileSize -Bytes $zipInfo.Length
    Bytes    = $zipInfo.Length
    SHA256   = $zipHash
})

# 8. Publish lightweight framework-dependent single-file archive (requires .NET 8 Desktop Runtime)
$fdPackageName = "ZeroInertia-v$version-$Runtime-framework-dependent"
$fdPublishDir = Join-Path $resolvedOutputRoot "_fd_publish"
$fdStageDir = Join-Path $resolvedOutputRoot $fdPackageName
$fdZipPath = Join-Path $resolvedOutputRoot "$fdPackageName.zip"
$fdZipShaPath = Join-Path $resolvedOutputRoot "$fdPackageName.zip.sha256"

if (Test-Path -LiteralPath $fdPublishDir) { Remove-Item -LiteralPath $fdPublishDir -Recurse -Force }
if (Test-Path -LiteralPath $fdStageDir) { Remove-Item -LiteralPath $fdStageDir -Recurse -Force }
if (Test-Path -LiteralPath $fdZipPath) { Remove-Item -LiteralPath $fdZipPath -Force }

Invoke-DotNetStep -Label "Publishing Framework-Dependent SystemOptimizer ($Configuration / $Runtime)" `
    -Arguments @("publish", $csprojPath, "-c", $Configuration, "-r", $Runtime, "-p:SelfContained=false", "-p:PublishSingleFile=true", "-o", $fdPublishDir, "-nologo") `
    -WorkingDirectory $repoRoot

New-Item -ItemType Directory -Path $fdStageDir -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $fdPublishDir "ZeroInertia.exe") -Destination (Join-Path $fdStageDir "ZeroInertia.exe") -Force
Copy-Item -LiteralPath (Join-Path $fdPublishDir "ZeroInertiaModule.psm1") -Destination (Join-Path $fdStageDir "ZeroInertiaModule.psm1") -Force
Copy-Item -LiteralPath $readmePath -Destination (Join-Path $fdStageDir "README.md") -Force
if (Test-Path -LiteralPath $releaseNotesPath) { Copy-Item -LiteralPath $releaseNotesPath -Destination (Join-Path $fdStageDir "RELEASE_NOTES.md") -Force }
if (Test-Path -LiteralPath $licensePath) { Copy-Item -LiteralPath $licensePath -Destination (Join-Path $fdStageDir "LICENSE") -Force }
if (Test-Path -LiteralPath $securityPath) { Copy-Item -LiteralPath $securityPath -Destination (Join-Path $fdStageDir "SECURITY.md") -Force }

Copy-Item -LiteralPath $noticesPath -Destination (Join-Path $fdStageDir "NOTICES.md") -Force

$fdFiles = Get-ChildItem -LiteralPath $fdStageDir -File | Sort-Object -Property Name
$fdChecksumLines = New-Object System.Collections.Generic.List[string]
foreach ($f in $fdFiles) {
    $fh = (Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $fdChecksumLines.Add(("{0}  {1}" -f $fh, $f.Name))
}
Write-Utf8NoBom -Path (Join-Path $fdStageDir "SHA256SUMS.txt") -Content (($fdChecksumLines -join "`n") + "`n")

$fdFilesToZip = Get-ChildItem -LiteralPath $fdStageDir -File | Sort-Object -Property Name | Select-Object -ExpandProperty FullName
Compress-Archive -LiteralPath $fdFilesToZip -DestinationPath $fdZipPath -Force
Remove-Item -LiteralPath $fdPublishDir -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $fdStageDir -Recurse -Force -ErrorAction SilentlyContinue

$fdZipInfo = Get-Item -LiteralPath $fdZipPath
$fdZipHash = (Get-FileHash -LiteralPath $fdZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Utf8NoBom -Path $fdZipShaPath -Content ("{0}  {1}`n" -f $fdZipHash, $fdZipInfo.Name)

$summaryRows.Add([PSCustomObject]@{
    Artifact = $fdZipInfo.Name
    Size     = Format-FileSize -Bytes $fdZipInfo.Length
    Bytes    = $fdZipInfo.Length
    SHA256   = $fdZipHash
})

# 9. Build the installer from the same staged files
$setupPath = Join-Path $resolvedOutputRoot "ZeroInertia-v$version-setup.exe"
foreach ($old in @($setupPath, "$setupPath.sha256")) {
    if (Test-Path -LiteralPath $old) { Remove-Item -LiteralPath $old -Force }
}
$iscc = @(
    (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
    (Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe"),
    (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe")
) | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1

if ($iscc) {
    Write-Host ""
    Write-Host "==> Building installer '$setupPath'" -ForegroundColor Cyan
    & $iscc /Qp "/DAppVersion=$version" "/DStageDir=$stageDir" "/O$resolvedOutputRoot" (Join-Path $repoRoot "installer\ZeroInertia.iss")
    if ($LASTEXITCODE -ne 0) { throw "Building the installer failed with exit code $LASTEXITCODE." }

    $setupInfo = Get-Item -LiteralPath $setupPath
    $setupHash = (Get-FileHash -LiteralPath $setupPath -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Utf8NoBom -Path "$setupPath.sha256" -Content ("{0}  {1}`n" -f $setupHash, $setupInfo.Name)
    $summaryRows.Add([PSCustomObject]@{
        Artifact = $setupInfo.Name
        Size     = Format-FileSize -Bytes $setupInfo.Length
        Bytes    = $setupInfo.Length
        SHA256   = $setupHash
    })
}
elseif ($RequireInstaller) {
    throw "Inno Setup 6 was not found, so the installer could not be built."
}
else {
    Write-Host ""
    Write-Host "==> Inno Setup 6 was not found. The installer was not built (winget install JRSoftware.InnoSetup)." -ForegroundColor Yellow
}

Write-Host ""
Write-Host "==> Release Package Summary (Zero Inertia v$version)" -ForegroundColor Green
$summaryRows | Format-Table -Property Artifact, Size, Bytes, SHA256 -AutoSize | Out-String | Write-Host
Write-Host "Staged folder      : $stageDir"
Write-Host "Self-contained zip : $zipPath"
Write-Host "Framework-dep zip  : $fdZipPath"
Write-Host "Archive hash       : $zipShaPath"
Write-Host "File hashes        : $rootShaSumsPath"
