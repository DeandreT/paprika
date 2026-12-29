[CmdletBinding(DefaultParameterSetName = 'Build')]
param(
    [Parameter(ParameterSetName = 'Build', Position = 0)]
    [Parameter(ParameterSetName = 'Supplied', Mandatory)][string]$OutputDirectory,
    [Parameter(ParameterSetName = 'Supplied', Mandatory)][string]$SourceDirectory,
    [Parameter(ParameterSetName = 'Supplied', Mandatory)][string]$PublishDirectory,
    [Parameter(ParameterSetName = 'Supplied', Mandatory)][string]$RestoreAssets,
    [Parameter(ParameterSetName = 'Supplied', Mandatory)][string]$PackageCache,
    [Parameter(ParameterSetName = 'Supplied', Mandatory)][string]$BuildManifest,
    [Parameter(ParameterSetName = 'Supplied', Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Revision
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $root 'artifacts/publish-platform' }
. "$PSScriptRoot/packaging/assembly.ps1"
$output = Get-FullPath $OutputDirectory
Assert-PlainPath $output
if (Test-Path -LiteralPath $output) { throw "Output already exists; choose a new -OutputDirectory: $output" }
foreach ($key in @('paprika__AzureKey', 'paprika__JevApiKey')) {
    if ([Environment]::GetEnvironmentVariable($key)) {
        throw 'Publish from a shell without provider credentials. Inject credentials only when running the finished package.'
    }
}
foreach ($oneDrive in @($env:OneDrive, $env:OneDriveCommercial, $env:OneDriveConsumer)) {
    if ($oneDrive -and ($output.Equals($oneDrive, [StringComparison]::OrdinalIgnoreCase) -or
        $output.StartsWith($oneDrive.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase))) {
        throw 'Publish output must be outside OneDrive.'
    }
}
$supplied = $PSCmdlet.ParameterSetName -eq 'Supplied'
$noticeOptions = @{}
if ($supplied) {
    $source = Get-FullPath $SourceDirectory
    $publish = Get-FullPath $PublishDirectory
    $assets = Get-FullPath $RestoreAssets
    $cache = Get-FullPath $PackageCache
    $manifestPath = Get-FullPath $BuildManifest
    Assert-FreshDestination $output @($source, $publish, $assets, $cache, $manifestPath)
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json -AsHashtable
    if ($manifest.revision -cne $Revision) { throw 'Unexpected build revision.' }
}
$scratch = Join-Path (Split-Path $output -Parent) ('package-' + [Guid]::NewGuid().ToString('N'))
$stage = Join-Path $scratch 'release'
$null = New-Item -ItemType Directory -Path $scratch
Push-Location -LiteralPath $root
try {
    $null = [IO.Directory]::CreateDirectory($stage)
    if ($supplied) {
        $root = Join-Path $scratch 'source'
        Assert-FileMap (Get-FileMap $source $root) $manifest.source
        $published = Get-FileMap $publish $stage
        Assert-FileMap $published $manifest.publish
        $assetsCopy = Join-Path $scratch 'project.assets.json'
        [IO.File]::Copy($assets, $assetsCopy)
        if ((Get-FileHash -LiteralPath $assetsCopy).Hash -ne $manifest.restoreAssets) { throw 'Restore assets hash mismatch.' }
        $packages = Assert-ApiBuild $stage $Revision $published $assetsCopy $cache
        Assert-FileMap $packages $manifest.packages
        $noticeOptions = @{ RestoreAssets = $assetsCopy; PackageCache = $cache }
    } else {
        & dotnet tool restore
        if ($LASTEXITCODE -ne 0) { throw 'Pinned tool restore failed.' }
        & dotnet csharpier check server
        if ($LASTEXITCODE -ne 0) { throw 'Backend formatting check failed.' }
    }
    Invoke-InDirectory (Join-Path $root 'client') {
        & bun install --frozen-lockfile
        if ($LASTEXITCODE -ne 0) { throw 'Frontend dependency installation failed.' }
        & bun run build --configuration production
        if ($LASTEXITCODE -ne 0) { throw 'Frontend production build failed.' }
    }
    if (!$supplied) {
        & dotnet publish server/paprika.Api.csproj --configuration Release --self-contained false --output $stage
        if ($LASTEXITCODE -ne 0) { throw 'Backend publish failed.' }
    }
    $browser = Join-Path $root 'client/dist/client/browser'
    if (-not (Test-Path -LiteralPath "$browser/index.html")) { throw 'Angular index.html was not produced.' }
    $null = Get-FileMap $browser "$stage/wwwroot"
    & "$PSScriptRoot/licensing/collect-notices.ps1" -PackageDirectory $stage -Root $root @noticeOptions
    Copy-Item -LiteralPath "$root/scripts/run-published.ps1" -Destination "$stage/run-published.ps1"
    Copy-Item -LiteralPath "$root/docs/packaging.md" -Destination "$stage/packaging.md"
    Copy-Item -LiteralPath "$root/docs/wolverine.md" -Destination "$stage/wolverine.md"
    Copy-Item -LiteralPath "$root/docs/workflows.md" -Destination "$stage/workflows.md"
    $guides = @('storage.md', 'recovery.md', 'platform-contract.md', 'platform-verification.md', 'quality-platform.md', 'connectors-platform.md', 'operations-platform.md', 'extraction-platform.md', 'flows-platform.md', 'office-intake.md', 'providers.md', 'tesseract-ocr.md', 'claude.md', 'jev-image.md')
    # Older releases did not ship these three guides, even when api.md existed in source.
    if (!$supplied -or (Select-String -LiteralPath "$root/scripts/publish.ps1" -SimpleMatch 'folder-scans.md' -Quiet)) {
        $guides += 'folder-scans.md', 'delivery-history.md', 'api.md'
    }
    foreach ($name in $guides) {
        Copy-Item -LiteralPath "$root/docs/$name" -Destination (Join-Path $stage $name)
    }
    foreach ($file in @('paprika.Api.dll', 'paprika.Api.runtimeconfig.json', 'wwwroot/index.html', 'wwwroot/assets/pdf.worker.min.mjs')) {
        if (-not (Test-Path -LiteralPath (Join-Path $stage $file))) { throw "Package is missing $file" }
    }
    Assert-PlainPath $output
    [IO.Directory]::Move($stage, $output) # Same volume; fails if another process created the destination.
    Write-Host "Published to $output"
    Write-Host "Run: pwsh -NoProfile -File `"$output/run-published.ps1`""
} finally {
    Pop-Location
    Remove-Item -LiteralPath $scratch -Recurse -Force
}
