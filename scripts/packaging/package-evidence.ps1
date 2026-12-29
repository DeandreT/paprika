# Compare the actual bytes used for the release with the trusted restore's archives.
# A signed package's raw archive hash is not necessarily its NuGet contentHash.
function Assert-PackageEntry($Entries, $Name, $Expected, $Key) {
    $entry = $Entries[$Name]
    if (!$entry -or !$entry.Length) { throw "Missing or empty package entry: $Key/$Name" }
    $stream = $entry.Open()
    try { $actual = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash }
    finally { $stream.Dispose() }
    if ($actual -ne $Expected) { throw "Package content mismatch: $Key/$Name" }
}

function Get-VerifiedPackageHash($Cache, $Key, $Lib, $RuntimeHashes) {
    # Optional license attributes are absent for some packages.
    Set-StrictMode -Version 1.0
    if ($Key -notmatch '^[\w][\w.-]*/[\w][\w.+-]*$' -or $Lib.path -ne $Key) { throw "Invalid package path: $Key" }
    $path = Join-Path $Cache $Lib.path
    $metadata = Join-Path $path '.nupkg.metadata'
    $archive = Join-Path $path ($Lib.path.Replace('/', '.') + '.nupkg')
    Assert-PlainPath $metadata
    Assert-PlainPath $archive
    $cached = Get-Content -LiteralPath $metadata -Raw | ConvertFrom-Json
    if (!$Lib.sha512 -or $cached.contentHash -cne $Lib.sha512) { throw "Cached restore differs for $Key" }

    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        $entries = @{}
        foreach ($entry in $zip.Entries) {
            $entries.Add([Uri]::UnescapeDataString($entry.FullName.Replace('\','/')), $entry)
        }
        foreach ($asset in $RuntimeHashes.Keys) {
            Assert-PackageEntry $entries $asset $RuntimeHashes[$asset] $Key
        }
        $spec = @(Get-ChildItem -LiteralPath $path -File -Filter '*.nuspec')
        if ($spec.Count -ne 1) { throw "Expected one nuspec for $Key" }
        Assert-PlainPath $spec[0].FullName
        Assert-PackageEntry $entries $spec[0].Name (Get-FileHash -LiteralPath $spec[0].FullName).Hash $Key
        $meta = ([xml][IO.File]::ReadAllText($spec[0].FullName)).package.metadata
        $version = ([string]$meta.version -split '\+')[0] -replace '^(\d+\.\d+\.\d+)\.0$', '$1'
        if ($version -match '^\d+\.\d+$') { $version += '.0' }
        if ("$($meta.id)/$version" -ne $Key) { throw "Unexpected nuspec identity for $Key" }
        foreach ($rel in $Lib.files) {
            $leaf = [IO.Path]::GetFileName($rel)
            if ($leaf -match '^(licen[cs]e|notices?|copying|copyright|third[-_. ]?party(?:[-_. ]?notices?)?|patents?)([-_. ].*)?$' -or
                ($meta.license.type -eq 'file' -and $rel -eq $meta.license.'#text')) {
                if ($rel -match '(^|[\\/])\.{0,2}([\\/]|$)|:') { throw "Invalid notice path for $Key" }
                $notice = [IO.Path]::Combine($path, $rel)
                Assert-PlainPath $notice
                Assert-PackageEntry $entries $rel (Get-FileHash -LiteralPath $notice).Hash $Key
            }
        }
        return (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
    } finally { $zip.Dispose() }
}
