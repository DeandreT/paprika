param(
    [string]$PackageDirectory = (Join-Path (Split-Path $PSScriptRoot -Parent) 'artifacts/publish-platform'),
    [string]$SeedPackageDirectory,
    [ValidatePattern('^[0-9a-f]{40}$')][string]$CandidateRevision
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/recovery-runtime.ps1"
$PSDefaultParameterValues = @{
    'Invoke-*:ConnectionTimeoutSeconds' = 10
    'Invoke-*:OperationTimeoutSeconds' = 20
    'Invoke-*:MaximumRedirection' = 0
    'Invoke-*:NoProxy' = $true
}
$previousRevision = 'fcacb62df6cf3857172b6b453d784dd320c60f6b'
if ($CandidateRevision -and (!$SeedPackageDirectory -or $CandidateRevision -eq $previousRevision)) {
    throw 'The pinned upgrade requires a seed package and a distinct candidate revision.'
}
function Get-PackageRuntime([string]$runtimePackage) {
    if (Test-Path -LiteralPath "$runtimePackage/paprika.Api.dll") {
        return @{ Dll = 'paprika.Api.dll'; Configuration = 'paprika'; Header = 'X-paprika' }
    }
    # A previous release can seed the upgrade fixture with its original contract.
    if (Test-Path -LiteralPath "$runtimePackage/PaperworkClassifier.Api.dll") {
        return @{ Dll = 'PaperworkClassifier.Api.dll'; Configuration = 'Paperwork'; Header = 'X-PaperworkClassifier' }
    }
    throw "Package is missing the application: $runtimePackage"
}
$package = (Resolve-Path -LiteralPath $PackageDirectory).Path
if (-not (Test-Path -LiteralPath "$package/paprika.Api.dll")) { throw 'Publish the application first.' }
$seedPackage = if ($SeedPackageDirectory) { (Resolve-Path -LiteralPath $SeedPackageDirectory).Path } else { $package }
$null = Get-PackageRuntime $seedPackage
if (Get-NetTCPConnection -LocalPort 5080 -State Listen -ErrorAction SilentlyContinue) { throw 'Recovery verification requires free port 5080; existing processes are never stopped.' }
$root = Join-Path ([IO.Path]::GetTempPath()) ('paprika recovery ' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path "$root/profile"
$api = $null
$hostProcess = $null
$base = 'http://127.0.0.1:5080'
$headers = @{}
function Stop-TestApi {
    if ($null -ne $script:api) {
        $process = $script:api
        $script:api = $null
        $unexpected = $process.HasExited
        try { Stop-RecoveryProcess $process } finally {
            # Waiting on the launcher alone doesn't wait on its dotnet child.
            if ($null -ne $script:hostProcess) {
                $child = $script:hostProcess
                $script:hostProcess = $null
                try {
                    if (!$child.WaitForExit(10000)) { throw 'Application did not stop with launcher.' }
                } finally { Stop-RecoveryProcess $child }
            }
        }
        if ($unexpected) { throw 'The application exited unexpectedly.' }
    }
}
function Start-TestApi([string]$data, [string]$runtimePackage = $package) {
    $runtime = Get-PackageRuntime $runtimePackage
    $script:headers = @{}
    $script:headers[$runtime.Header] = '1'
    if ($CandidateRevision) {
        $info = New-IsolatedProcess pwsh @('-NoProfile', '-NonInteractive', '-File', "$runtimePackage/run-published.ps1")
    } else {
        $info = New-IsolatedProcess dotnet @("$runtimePackage/$($runtime.Dll)", '--contentRoot', $runtimePackage)
    }
    $info.Environment['Logging__LogLevel__Default'] = 'Error'
    $info.Environment[($runtime.Configuration + '__Mode')] = 'Simulation'
    $info.Environment[($runtime.Configuration + '__DataDirectory')] = $data
    $info.Environment[($runtime.Configuration + '__Operations__Mode')] = 'local'
    $info.Environment[($runtime.Configuration + '__Hosting__Url')] = $base
    $script:api = [Diagnostics.Process]::Start($info)
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(60)
    while ([DateTimeOffset]::UtcNow -lt $deadline -and -not $script:api.HasExited) {
        Start-Sleep -Milliseconds 300
        $listener = Get-NetTCPConnection -LocalAddress 127.0.0.1 -LocalPort 5080 -State Listen -ErrorAction SilentlyContinue
        if (!$listener) { continue }
        $server = Get-Process -Id $listener.OwningProcess
        $ownerId = if ($CandidateRevision) { $server.Parent.Id } else { $server.Id }
        if ($ownerId -ne $script:api.Id -or $server.HasExited) { throw 'Port 5080 is not owned by the test application.' }
        if ($CandidateRevision) { $script:hostProcess = $server }
        if ((Invoke-RestMethod "$base/api/health").status -ne 'ok') { throw 'API health check failed.' }
        $config = Invoke-RestMethod "$base/api/config"
        if ($config.mode -ne 'simulation' -or $config.ocrConfigured -or $config.classifierConfigured) { throw 'Recovery must run without live providers.' }
        if ($CandidateRevision -and (Download-Hash "$base/" "$root/index.html") -ne (Get-FileHash -LiteralPath "$runtimePackage/wwwroot/index.html").Hash) {
            throw 'Launcher did not serve the packaged UI.'
        }
        return
    }
    throw 'Isolated recovery API did not become ready without provider credentials.'
}
function Wait-Status([string]$url, [string]$status, [switch]$Delivery) {
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(30)
    do {
        $value = Invoke-RestMethod $url
        if ($Delivery) {
            if ($value.Count -ne 1) { throw 'Expected exactly one delivery.' }
            $value = $value[0]
        }
        if ($value.status -eq $status) { return $value }
        Start-Sleep -Milliseconds 200
    } while ([DateTimeOffset]::UtcNow -lt $deadline)
    throw "Timed out waiting for $status."
}
function Download-Hash([string]$url, [string]$file) {
    Invoke-WebRequest $url -OutFile $file
    return (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
}
function Assert-PreservedJson([string]$beforeText, [string]$afterText, [string]$reason, [switch]$AllowMissingWorkflow) {
    $before = ConvertFrom-Json -InputObject $beforeText -NoEnumerate
    $after = ConvertFrom-Json -InputObject $afterText -NoEnumerate
    $a = @($before)
    $b = @($after)
    if ($a.Count -ne $b.Count) { throw "$reason changed item count." }
    for ($i = 0; $i -lt $a.Count; $i++) {
        if (-not ($a[$i].PSObject.Properties.Name -contains 'workflow')) {
            # New public metadata is additive; all pre-existing fields must still match.
            if (-not ($b[$i].PSObject.Properties.Name -contains 'workflow') -or
                -not ($b[$i].PSObject.Properties.Name -contains 'testRun') -or
                $b[$i].testRun -ne $false -or
                ($null -eq $b[$i].workflow -and -not $AllowMissingWorkflow) -or
                ($null -ne $b[$i].workflow -and ($b[$i].workflow.hash -notmatch '^[A-Fa-f0-9]{64}$' -or
                $b[$i].workflow.version -lt 1 -or $b[$i].workflow.releaseVersion -lt 1))) {
                throw "$reason has invalid additive workflow provenance."
            }
            $b[$i].PSObject.Properties.Remove('workflow')
            $b[$i].PSObject.Properties.Remove('testRun')
        }
        $oldNode = [System.Text.Json.Nodes.JsonNode]::Parse(($a[$i] | ConvertTo-Json -Depth 60 -Compress))
        $newNode = [System.Text.Json.Nodes.JsonNode]::Parse(($b[$i] | ConvertTo-Json -Depth 60 -Compress))
        if (-not [System.Text.Json.Nodes.JsonNode]::DeepEquals($oldNode, $newNode)) { throw "$reason changed existing fields." }
    }
}
function Assert-Rejected([string]$backup, [string]$target, [string]$reason, [string]$expectedError) {
    $rejected = $false
    try { & "$PSScriptRoot/restore.ps1" -BackupDirectory $backup -DataDirectory $target } catch {
        if ($_.Exception.Message -ne $expectedError) { throw "$reason failed for the wrong reason: $($_.Exception.Message)" }
        $rejected = $true
    }
    if (-not $rejected -or (Test-Path -LiteralPath $target)) { throw "$reason was not rejected atomically." }
}
function New-SeedPacket([int]$number) {
    $created = Invoke-RestMethod "$base/api/packets/demo" -Method Post -Headers $headers
    $packet = Wait-Status "$base/api/packets/$($created.id)" 'review'
    foreach ($document in $packet.documents) {
        if ($document.type -ne 'unknown') { $document.businessReference = "SYNTHETIC-RECOVERY-$number" }
    }
    foreach ($approve in @($false, $true)) {
        $body = @{ revision = $packet.revision; documents = $packet.documents; approve = $approve } | ConvertTo-Json -Depth 40
        $packet = Invoke-RestMethod "$base/api/packets/$($packet.id)/review" -Method Put -Headers $headers -ContentType 'application/json' -Body $body
    }
    if ($packet.status -ne 'approved') { throw 'Fixture was not approved.' }
    $history = Invoke-RestMethod "$base/api/packets/$($packet.id)/history" | ConvertTo-Json -Depth 40 -Compress
    $originals = @{}
    foreach ($sourceId in ($packet.pages.sourceId | Sort-Object -Unique)) {
        $originals[$sourceId] = Download-Hash "$base/api/packets/$($packet.id)/sources/$sourceId" "$root/source-$sourceId"
    }
    if (!$originals.Count) { throw 'No originals in historical packet.' }
    if ($CandidateRevision) {
        if (Compare-Object @($originals.Keys) @($packet.reviewSources.id) -CaseSensitive) { throw 'Incomplete historical source set.' }
        foreach ($source in $packet.reviewSources) {
            if ($source.sha256 -ne $originals[$source.id]) { throw 'Historical source digest mismatch.' }
        }
    }
    $exports = @{}
    $zipPath = if ($number -eq 1) { "$root/export-before.zip" } else { "$root/second.zip" }
    $exports['export'] = Download-Hash "$base/api/packets/$($packet.id)/export" $zipPath
    if ($CandidateRevision) {
        foreach ($document in $packet.documents) {
            $route = "documents/$($document.id)/download"
            $exports[$route] = Download-Hash "$base/api/packets/$($packet.id)/$route" "$root/document.pdf"
        }
    }
    $body = @{ revision = $packet.revision; scenario = 'success' } | ConvertTo-Json
    $null = Invoke-RestMethod "$base/api/packets/$($packet.id)/deliveries" -Method Post -Headers $headers -ContentType 'application/json' -Body $body
    $delivery = Wait-Status "$base/api/packets/$($packet.id)/deliveries" 'delivered' -Delivery
    Assert-Receipt $delivery
    return @{ packet = $packet; history = $history; originals = $originals; delivery = $delivery; exports = $exports }
}
function Assert-Receipt($record) {
    $file = "$root/download.zip"
    if ((Download-Hash "$base$($record.artifactUrl)" $file) -ne $record.sha256) { throw 'Delivery digest mismatch.' }
    $zip = [IO.Compression.ZipFile]::OpenRead($file)
    try {
        $entries = @($zip.Entries | Where-Object FullName -eq 'delivery-receipt.json')
        if ($entries.Count -ne 1 -or !($zip.Entries.FullName -match '\.pdf$')) { throw 'Expected one receipt and exported PDFs.' }
        $reader = [IO.StreamReader]::new($entries[0].Open())
        try { $receipt = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
        if ($receipt.deliveryId -cne $record.id -or $receipt.packetId -cne $record.packetId -or
            $receipt.revision -ne $record.revision -or $receipt.transport -ne 'simulation' -or $receipt.externalSystemContacted -ne $false) {
            throw 'Wrong simulation receipt.'
        }
    } finally { $zip.Dispose() }
}
function Assert-Seeds {
    foreach ($seed in $seeds) {
        $url = "$base/api/packets/$($seed.packet.id)"
        $current = Invoke-RestMethod $url
        if ($current.status -ne 'approved' -or $current.revision -ne $seed.packet.revision) { throw 'Approval/revision changed.' }
        Assert-PreservedJson $seed.history (Invoke-RestMethod "$url/history" | ConvertTo-Json -Depth 40 -Compress) 'Review history'
        $ids = @($current.pages.sourceId | Sort-Object -Unique)
        if (Compare-Object @($seed.originals.Keys) $ids -CaseSensitive) { throw 'Original source set changed.' }
        foreach ($id in $ids) {
            if ((Download-Hash "$url/sources/$id" "$root/source-$id") -ne $seed.originals[$id]) { throw 'Original bytes changed.' }
        }
        if ($CandidateRevision) {
            if (Compare-Object @($seed.originals.Keys) @($current.reviewSources.id) -CaseSensitive) { throw 'Review source set changed.' }
            foreach ($route in $seed.exports.Keys) {
                if ((Download-Hash "$url/$route" "$root/approved.bin") -ne $seed.exports[$route]) { throw 'Approved export bytes changed.' }
            }
        }
        $records = Invoke-RestMethod "$url/deliveries"
        if ($records.Count -ne 1) { throw 'Delivery missing or duplicated.' }
        Assert-PreservedJson ($seed.delivery | ConvertTo-Json -Depth 40) ($records[0] | ConvertTo-Json -Depth 40) 'Delivery record' -AllowMissingWorkflow
        Assert-Receipt $records[0]
    }
}
function Assert-ImmutableFiles([string]$directory) {
    foreach ($seed in $seeds) {
        if ($CandidateRevision) { Assert-Tree $seed.files "$directory/$($seed.packet.id)" }
        foreach ($id in $seed.originals.Keys) {
            if ((Get-FileHash -LiteralPath "$directory/$($seed.packet.id)/$id.pdf").Hash -ne $seed.originals[$id]) { throw 'Stored original differs from historical bytes.' }
        }
        if ((Get-FileHash -LiteralPath "$directory/deliveries/$($seed.delivery.id).zip").Hash -ne $seed.delivery.sha256) { throw 'Stored receipt differs from historical bytes.' }
    }
}
try {
    if ($CandidateRevision) {
        Copy-RecoveryPackage $seedPackage "$root/previous install" $previousRevision
        Copy-RecoveryPackage $package "$root/current install" $CandidateRevision
        $seedPackage = "$root/previous install"
        $package = "$root/current install"
    }
    Start-TestApi "$root/original" $seedPackage
    $seeds = @(New-SeedPacket 1; New-SeedPacket 2)
    $packet = $seeds[0].packet
    $history = $seeds[0].history
    if ($packet.id -eq $seeds[1].packet.id -or $seeds[0].delivery.id -eq $seeds[1].delivery.id) { throw 'Expected independent fixtures.' }
    Stop-TestApi
    Complete-Fixture original
    foreach ($seed in $seeds) {
        $seed.files = @(Get-TreeHashes "$root/original/$($seed.packet.id)")
        if ($CandidateRevision -and $seed.files.Count -ne ($seed.originals.Count + $seed.exports.Count)) {
            throw 'Expected a file for each original, approved PDF and approved ZIP.'
        }
    }
    Assert-ImmutableFiles "$root/original"
    if ($CandidateRevision) { Assert-Storage "$root/original" }
    $null = Invoke-RecoveryCommand python @('-I', "$PSScriptRoot/probe-legacy-records.py", 'capture', "$root/original/jobs.sqlite", "$root/legacy-records.json")
    Start-TestApi "$root/original"
    Assert-Seeds
    Stop-TestApi
    Complete-Fixture original
    Assert-ImmutableFiles "$root/original"
    Assert-Storage "$root/original"
    $stopped = @(Get-TreeHashes "$root/original")
    & "$PSScriptRoot/backup.ps1" -DataDirectory "$root/original" -OutputDirectory "$root/backup"
    Assert-Tree $stopped "$root/backup/data"
    Assert-Storage "$root/backup" -Backup
    & "$PSScriptRoot/restore.ps1" -BackupDirectory "$root/backup" -DataDirectory "$root/restored"
    Assert-Tree $stopped "$root/restored"
    Assert-Storage "$root/restored"
    # Hide the original so stale absolute paths cannot make a broken restore appear successful.
    Move-Item -LiteralPath "$root/original" -Destination "$root/offline"
    Start-TestApi "$root/restored"
    Assert-Seeds
    $recovered = Invoke-RestMethod "$base/api/packets/$($packet.id)"
    $null = Download-Hash "$base/api/packets/$($packet.id)/export" "$root/export-after.zip"
    # PDF/ZIP generation timestamps may differ; compare provenance and require actual PDF entries.
    $beforeZip = [IO.Compression.ZipFile]::OpenRead("$root/export-before.zip")
    $afterZip = [IO.Compression.ZipFile]::OpenRead("$root/export-after.zip")
    try {
        $beforeNames = @($beforeZip.Entries.FullName | Sort-Object)
        $afterNames = @($afterZip.Entries.FullName | Sort-Object)
        if (($beforeNames -join '|') -ne ($afterNames -join '|') -or -not ($afterNames -match '\.pdf$')) { throw 'Recovered export is incomplete.' }
        foreach ($entry in $beforeZip.Entries | Where-Object FullName -Match '\.json$') {
            $a = [IO.StreamReader]::new($entry.Open())
            $b = [IO.StreamReader]::new($afterZip.GetEntry($entry.FullName).Open())
            try { Assert-PreservedJson $a.ReadToEnd() $b.ReadToEnd() 'Recovered export provenance' } finally { $a.Dispose(); $b.Dispose() }
        }
    } finally { $beforeZip.Dispose(); $afterZip.Dispose() }
    # A restored database must execute fresh handlers, not only serve archived artifacts.
    $body = @{ revision = $recovered.revision } | ConvertTo-Json
    $rerun = Invoke-RestMethod "$base/api/packets/$($recovered.id)/reprocess" -Method Post -Headers $headers -ContentType 'application/json' -Body $body
    $rerun = Wait-Status "$base/api/packets/$($rerun.id)" 'review'
    if ($rerun.parentPacketId -ne $recovered.id -or $rerun.pages.Count -ne $recovered.pages.Count) { throw 'Processing did not resume correctly from recovered originals.' }
    foreach ($document in $rerun.documents) {
        if ($document.type -ne 'unknown') { $document.businessReference = 'SYNTHETIC-RETRY' }
    }
    $body = @{ revision = $rerun.revision; documents = $rerun.documents; approve = $true } | ConvertTo-Json -Depth 40
    $rerun = Invoke-RestMethod "$base/api/packets/$($rerun.id)/review" -Method Put -Headers $headers -ContentType 'application/json' -Body $body
    $url = "$base/api/packets/$($rerun.id)/deliveries"
    $body = @{ revision = $rerun.revision; scenario = 'transient-once' } | ConvertTo-Json
    $queued = Invoke-RestMethod $url -Method Post -Headers $headers -ContentType 'application/json' -Body $body
    $freshDelivery = Wait-Status $url 'delivered' -Delivery
    $duplicate = Invoke-RestMethod $url -Method Post -Headers $headers -ContentType 'application/json' -Body $body
    if ($freshDelivery.attempts -ne 2 -or $freshDelivery.scenario -ne 'transient-once' -or
        $freshDelivery.packetId -cne $rerun.id -or $freshDelivery.revision -ne $rerun.revision -or
        $queued.id -cne $freshDelivery.id -or $duplicate.id -cne $freshDelivery.id) { throw 'Expected one delivery identity across two attempts.' }
    Assert-Receipt $freshDelivery
    Assert-PreservedJson $history (Invoke-RestMethod "$base/api/packets/$($recovered.id)/history" | ConvertTo-Json -Depth 40 -Compress) 'Approved parent history after fresh processing'
    Stop-TestApi
    # A second startup must not re-import stale legacy delivery rows or requeue completed work.
    Start-TestApi "$root/restored"
    Assert-Seeds
    $newDeliveries = Invoke-RestMethod $url
    if ($newDeliveries.Count -ne 1) { throw 'Another startup duplicated completed work.' }
    Assert-PreservedJson ($freshDelivery | ConvertTo-Json -Depth 40 -Compress) ($newDeliveries[0] | ConvertTo-Json -Depth 40 -Compress) 'Fresh delivery after another startup'
    Assert-Receipt $newDeliveries[0]
    Stop-TestApi
    Complete-Fixture restored
    Assert-ImmutableFiles "$root/restored"
    $results = @(Get-ChildItem -LiteralPath "$root/restored/deliveries" -File -Filter '*.zip')
    if ($results.Count -ne 3 -or (Get-FileHash -LiteralPath "$root/restored/deliveries/$($freshDelivery.id).zip").Hash -ne $freshDelivery.sha256) {
        throw 'Expected exactly one additional receiver result.'
    }
    Assert-Storage "$root/restored"
    $null = Invoke-RecoveryCommand python @('-I', "$PSScriptRoot/probe-legacy-records.py", 'verify', "$root/restored/jobs.sqlite", "$root/legacy-records.json")
    $firstId = @($seeds[0].originals.Keys)[0]
    Copy-Item -LiteralPath "$root/offline" -Destination "$root/bad source" -Recurse
    [IO.File]::AppendAllText("$root/bad source/$($packet.id)/$firstId.pdf", 'changed')
    Assert-Storage "$root/bad source" -Damaged
    if ($CandidateRevision) {
        Copy-Item -LiteralPath "$root/offline" -Destination "$root/bad export" -Recurse
        $bundle = @(Get-ChildItem -LiteralPath "$root/bad export/$($seeds[1].packet.id)/exports" -File -Recurse -Filter '*.zip')
        if ($bundle.Count -ne 1) { throw 'Expected a single approved bundle.' }
        [IO.File]::AppendAllText($bundle[0].FullName, 'changed')
        Assert-Storage "$root/bad export" -Damaged
    }
    Copy-Item -LiteralPath "$root/backup" -Destination "$root/bad backup" -Recurse
    [IO.File]::AppendAllText("$root/bad backup/data/deliveries/$($seeds[1].delivery.id).zip", 'changed')
    Assert-Storage "$root/bad backup" -Backup -Damaged
    Copy-Item -LiteralPath "$root/backup" -Destination "$root/tampered" -Recurse
    [IO.File]::AppendAllText("$root/tampered/data/jobs.sqlite", 'tampered')
    Assert-Rejected "$root/tampered" "$root/rejected-tamper" 'Tampered backup' 'Backup integrity validation failed.'
    Copy-Item -LiteralPath "$root/backup" -Destination "$root/path-tests" -Recurse
    # Traversal must fail path validation even when the outside file exists with a matching hash.
    [IO.File]::WriteAllText("$root/path-tests/escape", 'outside-data-sentinel')
    $sentinelHash = (Get-FileHash -LiteralPath "$root/path-tests/escape" -Algorithm SHA256).Hash
    $manifestText = Get-Content -LiteralPath "$root/backup/manifest.json" -Raw
    foreach ($badPath in @('../escape', '..\escape', '/absolute', 'C:\absolute', 'jobs.sqlite:stream', './jobs.sqlite', 'folder//file', 'NUL', 'folder./file')) {
        $manifest = $manifestText | ConvertFrom-Json
        $manifest.files[0].path = $badPath
        if ($badPath -in @('../escape', '..\escape')) {
            $manifest.files[0].length = (Get-Item -LiteralPath "$root/path-tests/escape").Length
            $manifest.files[0].sha256 = $sentinelHash
        }
        $manifest | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath "$root/path-tests/manifest.json" -Encoding utf8NoBOM
        Assert-Rejected "$root/path-tests" "$root/rejected-path" "Unsafe path $badPath" 'Invalid path in backup manifest.'
    }
    if ((Get-FileHash -LiteralPath "$root/path-tests/escape" -Algorithm SHA256).Hash -ne $sentinelHash) { throw 'Traversal sentinel changed.' }
    Assert-Tree $stopped "$root/offline"
    Assert-Tree $stopped "$root/backup/data"
    Write-Host 'PASS: both approved packets, all originals, history, provenance and receipts survived recovery; one retried delivery survived restart; corruption and unsafe manifest paths rejected.'
} finally {
    try { Stop-TestApi } finally {
        if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
    }
}
