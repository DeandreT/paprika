# Synthetic checks only. Invalid inputs must fail before any install, build or restore.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/assembly.ps1"
function Expect-Failure([string]$Pattern, [scriptblock]$Action) {
    try { & $Action } catch {
        if ($_.Exception.Message -notmatch $Pattern) { throw }
        return
    }
    throw "Expected failure: $Pattern"
}

$work = Join-Path ([IO.Path]::GetTempPath()) ('assembly-' + [guid]::NewGuid().ToString('N'))
$source = Join-Path $work 'source'
$api = Join-Path $work 'publish'
$cache = Join-Path $work 'cache'
$output = Join-Path $work '[release]/output'
$manifest = Join-Path $work 'evidence.json'
$assets = Join-Path $work 'assets.json'
$revision = 'a' * 40
$arguments = @{
    SourceDirectory = $source; PublishDirectory = $api; RestoreAssets = $assets; PackageCache = $cache
    BuildManifest = $manifest; Revision = $revision; OutputDirectory = $output
}
$assemble = { & "$PSScriptRoot/../publish.ps1" @arguments }
$null = New-Item -ItemType Directory -Path $work
try {
    foreach ($dir in $source, $api, $cache) { $null = [IO.Directory]::CreateDirectory($dir) }
    [IO.File]::WriteAllText("$source/sample", 'original')
    [IO.File]::WriteAllText("$api/sample.dll", 'sample')
    [IO.File]::WriteAllText($assets, '{}')
    $evidence = @{
        revision = $revision; source = Get-FileMap $source; publish = Get-FileMap $api
        restoreAssets = (Get-FileHash -LiteralPath $assets).Hash
    }
    Expect-Failure 'Missing build input' $assemble
    [IO.File]::WriteAllText($manifest, ($evidence | ConvertTo-Json))
    $arguments.Revision = 'b' * 40
    Expect-Failure 'Unexpected build revision' $assemble
    $arguments.Revision = $revision
    [IO.File]::WriteAllText("$source/sample", 'modified')
    Expect-Failure 'evidence differs for sample' $assemble
    [IO.File]::WriteAllText("$source/sample", 'original')
    [IO.File]::WriteAllText("$api/.stale", 'extra')
    Expect-Failure 'file set differs' $assemble
    [IO.File]::Delete("$api/.stale")
    [IO.File]::WriteAllText("$api/sample.dll", 'modified')
    Expect-Failure 'evidence differs for sample.dll' $assemble
    [IO.File]::WriteAllText("$api/sample.dll", 'sample')
    [IO.File]::WriteAllText($assets, 'changed')
    Expect-Failure 'Restore assets hash mismatch' $assemble
    $parent = Split-Path $output -Parent
    Invoke-InDirectory $parent {
        if ($PWD.ProviderPath -ne $parent) { throw 'Bracketed staging path was not literal.' }
    }
    if ((Test-Path -LiteralPath $output) -or (Get-ChildItem -LiteralPath $parent -Filter 'package-*')) {
        throw 'Failed assembly left output or scratch.'
    }
    Assert-FileMap (Get-FileMap $source) $evidence.source
    Expect-Failure 'Unexpected publish file' { Assert-ApiBuild $api $revision @{'manifest.json' = 'abc'} $assets }
    Assert-ApiRevision "1.0.0+$revision" $revision
    Expect-Failure 'informational version' { Assert-ApiRevision '1.0.0' $revision }
    Expect-Failure 'informational version' { Assert-ApiRevision "1.0.0+$revision" ('b' * 40) }
    $arguments.OutputDirectory = Join-Path $source 'nested'
    Expect-Failure 'outside the input' $assemble
    $arguments.OutputDirectory = $source
    Expect-Failure 'Output already exists' $assemble
    Assert-FileMap (Get-FileMap $source) $evidence.source

    $linkType = if ($IsWindows) { 'Junction' } else { 'SymbolicLink' }
    $link = Join-Path $api 'linked'
    $null = New-Item -ItemType $linkType -Path $link -Target $source
    try {
        Expect-Failure 'Linked input' { Get-FileMap $api }
        Expect-Failure 'Linked path' { Assert-FreshDestination (Join-Path $link 'nested') @($source) }
    } finally { Remove-Item -LiteralPath $link -Force }
    Assert-FileMap (Get-FileMap $source) $evidence.source

    # A real ZIP with synthetic bytes: the NuGet contentHash is deliberately not the archive hash.
    $package = Join-Path $cache 'example/1.0.0'
    $original = Join-Path $work '[trusted]'
    $null = [IO.Directory]::CreateDirectory("$original/lib")
    $null = [IO.Directory]::CreateDirectory($package)
    $spec = '<package><metadata><id>Example</id><version>1.0.0</version></metadata></package>'
    [IO.File]::WriteAllText("$original/Example.nuspec", $spec)
    [IO.File]::WriteAllText("$original/lib/Example.dll", 'correct runtime')
    [IO.File]::WriteAllText("$original/LICENSE", 'original terms')
    $archive = "$package/example.1.0.0.nupkg"
    [IO.Compression.ZipFile]::CreateFromDirectory($original, $archive)
    [IO.File]::WriteAllText("$package/.nupkg.metadata", '{"contentHash":"example"}')
    [IO.File]::WriteAllText("$package/example.nuspec", $spec)
    [IO.File]::WriteAllText("$package/LICENSE", 'original terms')
    $deps = @{
        libraries = @{'paprika.Api/1' = @{type = 'project'}; 'Example/1.0.0' = @{type = 'package'; sha512 = 'sha512-example'}}
        runtimeTarget = @{name = 'test'}
        targets = @{test = @{'Example/1.0.0' = @{runtime = @{'lib/Example.dll' = @{}}}}}
    }
    $restore = @{
        project = @{restore = @{projectName = 'paprika.Api'}; frameworks = @{'net10.0' = @{}}}
        libraries = @{'Example/1.0.0' = @{type = 'package'; sha512 = 'example'; path = 'example/1.0.0'; files = @('LICENSE')}}
    }
    $files = @{'Example.dll' = (Get-FileHash -LiteralPath "$original/lib/Example.dll").Hash}
    $trusted = Assert-Dependencies $deps $restore $files $cache
    Assert-FileMap $trusted @{'Example/1.0.0' = (Get-FileHash -LiteralPath $archive).Hash}
    Expect-Failure 'Missing runtime asset' { Assert-Dependencies $deps $restore @{} $cache }
    foreach ($content in 'stale runtime', '') {
        [IO.File]::WriteAllText("$api/Example.dll", $content)
        $mixed = Get-FileMap $api
        $mixed.Remove('sample.dll')
        Expect-Failure 'Package content mismatch: Example/1.0.0/lib/Example.dll' { Assert-Dependencies $deps $restore $mixed $cache }
    }
    [IO.File]::WriteAllText("$package/LICENSE", 'old terms')
    Expect-Failure 'Package content mismatch: Example/1.0.0/LICENSE' { Assert-Dependencies $deps $restore $files $cache }
    [IO.File]::WriteAllText("$package/LICENSE", 'original terms')
    [IO.File]::WriteAllText("$package/example.nuspec", 'old spec')
    Expect-Failure 'Package content mismatch: Example/1.0.0/example.nuspec' { Assert-Dependencies $deps $restore $files $cache }
    [IO.File]::WriteAllText("$package/example.nuspec", $spec)
    [IO.File]::WriteAllText("$original/other", 'different archive')
    [IO.File]::Delete($archive)
    [IO.Compression.ZipFile]::CreateFromDirectory($original, $archive)
    Expect-Failure 'Build evidence differs' { Assert-FileMap (Assert-Dependencies $deps $restore $files $cache) $trusted }
    $wrongIdentity = $spec.Replace('Example', 'Other')
    [IO.File]::WriteAllText("$package/example.nuspec", $wrongIdentity)
    [IO.File]::WriteAllText("$original/Example.nuspec", $wrongIdentity)
    [IO.File]::Delete($archive)
    [IO.Compression.ZipFile]::CreateFromDirectory($original, $archive)
    Expect-Failure 'Unexpected nuspec identity' { Assert-Dependencies $deps $restore $files $cache }
    $restore.libraries['Example/1.0.0'].sha512 = 'different'
    Expect-Failure 'evidence differ for Example/1' { Assert-Dependencies $deps $restore $files $cache }
    Write-Host 'Package assembly input checks passed.'
} finally { Remove-Item -LiteralPath $work -Recurse -Force }
