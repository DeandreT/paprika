# Helpers shared by the trusted build producer and the Windows assembler.
function Get-FullPath([string]$Path) {
    return [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Path, $PWD.ProviderPath))
}

function Invoke-InDirectory([string]$Directory, [scriptblock]$Action) {
    Push-Location -LiteralPath $Directory
    try { & $Action } finally { Pop-Location }
}

function Assert-PlainPath([string]$Path) {
    # Check parents first: even a regular leaf may be reached through a junction.
    $parent = [IO.Path]::GetDirectoryName($Path)
    if ($parent) { Assert-PlainPath $parent }
    $item = [IO.FileInfo]::new($Path)
    if ([int]$item.Attributes -ne -1 -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Linked path not allowed: $Path"
    }
}

function Assert-FreshDestination($Destination, [string[]]$Inputs) {
    Assert-PlainPath $Destination
    if (Test-Path -LiteralPath $Destination) { throw "Output already exists: $Destination" }
    foreach ($inputPath in $Inputs) {
        Assert-PlainPath $inputPath
        if (!(Test-Path -LiteralPath $inputPath)) { throw "Missing build input: $inputPath" }
        $prefix = $inputPath.TrimEnd('\','/') + [IO.Path]::DirectorySeparatorChar
        if ($Destination.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Output must be outside the input directories.'
        }
    }
}

function Get-PlainFiles($Directory) {
    foreach ($item in ([IO.DirectoryInfo]::new($Directory)).EnumerateFileSystemInfos()) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked input: $item" }
        if ($item -is [IO.DirectoryInfo]) { Get-PlainFiles $item.FullName }
        else { $item.FullName }
    }
}

function Get-FileMap($Directory, $CopyTo) {
    Assert-PlainPath $Directory
    $files = [hashtable]::new([StringComparer]::Ordinal)
    foreach ($path in (Get-PlainFiles $Directory)) {
        $relative = [IO.Path]::GetRelativePath($Directory, $path).Replace([IO.Path]::DirectorySeparatorChar, [char]'/')
        if ($relative -match '[:\\]') { throw "Non-portable input path: $relative" }
        if ($CopyTo) {
            $target = [IO.Path]::Combine($CopyTo, $relative)
            $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
            [IO.File]::Copy($path, $target)
            $path = $target
        }
        $files.Add($relative, (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash)
    }
    if (!$files.Count) { throw "Empty input: $Directory" }
    return $files
}

function Assert-FileMap($Actual, $Expected) {
    if ($Expected -isnot [Collections.IDictionary] -or $Actual.Count -ne $Expected.Count) {
        throw 'Build file set differs from manifest.'
    }
    foreach ($name in $Actual.Keys) {
        if (!$Expected.Contains($name) -or $Actual[$name] -ne $Expected[$name]) {
            throw "Build evidence differs for $name"
        }
    }
}

function Assert-ApiRevision($Version, $Revision) {
    if ($Revision -cnotmatch '^[0-9a-f]{40}$' -or $Version -cnotmatch "[+.]$Revision`$") {
        throw 'API informational version does not match the source revision.'
    }
}

. "$PSScriptRoot/package-evidence.ps1"

function Assert-ApiBuild($Directory, $Revision, $Files, $AssetsFile, $Cache) {
    foreach ($name in $Files.Keys) {
        # Accept only bare publish artifacts, never an already assembled package or build inputs.
        if ($name -notmatch '^paprika\.Api(\.exe|\.pdb|\.(deps|runtimeconfig|staticwebassets\.endpoints)\.json)?$' -and
            $name -notmatch '^(web\.config|[^/]+\.dll|[\w-]+/[^/]+\.resources\.dll)$' -and
            $name -notmatch '^runtimes/.+/(?:[^/]+\.(dll|so(\.\d+)*|dylib|a|lib|wasm)|LICENSE(\.txt)?)$') {
            throw "Unexpected publish file: $name"
        }
    }
    $version = [Diagnostics.FileVersionInfo]::GetVersionInfo("$Directory/paprika.Api.dll").ProductVersion
    Assert-ApiRevision $version $Revision
    $runtime = Get-Content -LiteralPath "$Directory/paprika.Api.runtimeconfig.json" -Raw | ConvertFrom-Json -AsHashtable
    if ($runtime.runtimeOptions.tfm -ne 'net10.0' -or !$runtime.runtimeOptions.Contains('frameworks') -or
        $runtime.runtimeOptions.frameworks.name -notcontains 'Microsoft.AspNetCore.App' -or
        $runtime.runtimeOptions.Contains('includedFrameworks')) {
        throw 'Expected a framework-dependent ASP.NET Core 10 publish.'
    }
    $deps = Get-Content -LiteralPath "$Directory/paprika.Api.deps.json" -Raw | ConvertFrom-Json -AsHashtable
    $assets = Get-Content -LiteralPath $AssetsFile -Raw | ConvertFrom-Json -AsHashtable
    Assert-Dependencies $deps $assets $Files $Cache
}

function Assert-Dependencies($deps, $assets, $Files, $Cache) {
    if ($assets.project.restore.projectName -ne 'paprika.Api' -or !$assets.project.frameworks.Contains('net10.0') -or
        !($deps.libraries.Keys -match '^paprika\.Api/')) { throw 'Expected API build and restore metadata.' }
    foreach ($key in $deps.libraries.Keys) {
        $pkg = $deps.libraries[$key]
        if ($pkg.type -eq 'package' -and (!$assets.libraries.Contains($key) -or
            $assets.libraries[$key].type -ne 'package' -or !$assets.libraries[$key].sha512 -or
            $pkg.sha512 -cne "sha512-$($assets.libraries[$key].sha512)")) {
            throw "Publish and restore evidence differ for $key"
        }
    }
    $target = $deps.targets[$deps.runtimeTarget.name]
    $required = @{}
    $runtimeHashes = @{}
    foreach ($key in $target.Keys) {
        $library = $target[$key]
        $runtimeHashes[$key] = @{}
        foreach ($group in 'runtime', 'native', 'resources', 'runtimeTargets') {
            if (!$library.Contains($group)) { continue }
            foreach ($asset in $library[$group].Keys) {
                $name = [IO.Path]::GetFileName($asset)
                if ($name -eq '_._') { continue }
                if ($group -eq 'runtimeTargets') { $name = $asset }
                if ($group -eq 'resources') { $name = "$($library[$group][$asset].locale)/$name" }
                if (!$Files.Contains($name)) { throw "Missing runtime asset: $name" }
                if ($deps.libraries[$key].type -eq 'package') {
                    $runtimeHashes[$key].Add($asset, $Files[$name])
                } elseif ($key -notmatch '^paprika\.Api/' -or $name -ne 'paprika.Api.dll') {
                    throw "Runtime asset has no restore evidence: $name"
                }
                $required[$name] = $true
            }
        }
    }
    foreach ($name in $Files.Keys) {
        if (($name -match '\.dll$|^runtimes/') -and !$required.Contains($name)) {
            throw "Unreferenced runtime asset: $name"
        }
    }
    $packages = @{}
    foreach ($key in $assets.libraries.Keys) {
        $lib = $assets.libraries[$key]
        if ($lib.type -eq 'package') {
            $packages[$key] = Get-VerifiedPackageHash $Cache $key $lib $runtimeHashes[$key]
        }
    }
    return $packages
}
