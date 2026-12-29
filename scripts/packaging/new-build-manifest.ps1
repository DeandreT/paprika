# Run on the trusted producer, before transferring the build. Does not change the export.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Revision,
    [Parameter(Mandatory)][string]$SourceDirectory,
    [Parameter(Mandatory)][string]$PublishDirectory,
    [Parameter(Mandatory)][string]$RestoreAssets,
    [Parameter(Mandatory)][string]$PackageCache,
    [Parameter(Mandatory)][string]$BuildManifest
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/assembly.ps1"
$source = Get-FullPath $SourceDirectory
$publish = Get-FullPath $PublishDirectory
$assets = Get-FullPath $RestoreAssets
$output = Get-FullPath $BuildManifest
$cache = Get-FullPath $PackageCache
Assert-FreshDestination $output @($source, $publish, $assets, $cache)

# Match a byte-exact tree export (not a checkout with line-ending conversion).
$sourceMap = Get-FileMap $source
$tree = & git -C $PSScriptRoot -c core.quotePath=false ls-tree -r --full-tree $Revision
if ($LASTEXITCODE -or $tree.Count -ne $sourceMap.Count) { throw 'Source set differs from Git tree.' }
$blobs = @{}
$names = @(foreach ($entry in $tree) {
    if ($entry -cnotmatch '^100(644|755) blob ([a-f0-9]{40})\t([^"\t]+)$') { throw "Unsupported tree entry: $entry" }
    $name = $Matches[3]
    if (!$sourceMap.Contains($name)) { throw "Missing source file: $name" }
    $blobs.Add($name, $Matches[2])
    $name
})
# Keep native command lines short on Windows. No writes to the Git object store.
for ($i = 0; $i -lt $names.Count; $i += 50) {
    $batch = @($names[$i..([Math]::Min($i + 50, $names.Count) - 1)])
    $ids = @(& git -C $source hash-object --no-filters -- @batch)
    if ($LASTEXITCODE -or $ids.Count -ne $batch.Count) { throw 'Git source verification failed.' }
    for ($j = 0; $j -lt $ids.Count; $j++) {
        if ($ids[$j] -ne $blobs[$batch[$j]]) { throw "Source differs from revision: $($batch[$j])" }
    }
}
$publishMap = Get-FileMap $publish
$packages = Assert-ApiBuild $publish $Revision $publishMap $assets $cache
$manifest = [ordered]@{
    revision = $Revision
    source = $sourceMap
    publish = $publishMap
    packages = $packages
    restoreAssets = (Get-FileHash -LiteralPath $assets -Algorithm SHA256).Hash
}
$json = [Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $manifest -Depth 4))
$stream = [IO.File]::Open($output, 'CreateNew', 'Write')
try { $stream.Write($json, 0, $json.Length) } finally { $stream.Dispose() }
