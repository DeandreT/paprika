# Helpers for recovery-check.ps1. All writes go under its disposable root.
function Copy-RecoveryPackage([string]$source, [string]$destination, [string]$revision) {
    if (Get-ChildItem -LiteralPath $source -Recurse -Force -Attributes ReparsePoint) {
        throw 'Use an ordinary package without links.'
    }
    Copy-Item -LiteralPath $source -Destination $destination -Recurse -Force
    foreach ($file in @(
        'paprika.Api.dll', 'paprika.Api.deps.json', 'paprika.Api.runtimeconfig.json', 'run-published.ps1',
        'packaging.md', 'storage.md', 'recovery.md', 'wwwroot/index.html', 'wwwroot/assets/pdf.worker.min.mjs',
        'COPYING', 'THIRD_PARTY_NOTICES.md', 'wwwroot/3rdpartylicenses.txt', 'wwwroot/notices/browser-packages.txt',
        'wwwroot/notices/pdfjs-dist/LICENSE', 'wwwroot/notices/pdfjs-dist/source-notices.txt',
        'notices/nuget.json', 'notices/native-assets.json', 'notices/terms/MIT.txt', 'notices/terms/Apache-2.0.txt'
    )) {
        if ((Get-Item -LiteralPath "$destination/$file").Length -le 0) { throw "Empty package file: $file" }
    }
    $version = [Diagnostics.FileVersionInfo]::GetVersionInfo("$destination/paprika.Api.dll").ProductVersion
    if ($version -cnotmatch "[+.]$revision`$") { throw "Package does not identify revision $revision." }
    $deps = Get-Content -LiteralPath "$destination/paprika.Api.deps.json" -Raw | ConvertFrom-Json -AsHashtable
    $inventory = Get-Content -LiteralPath "$destination/notices/nuget.json" -Raw | ConvertFrom-Json
    $published = @($inventory | Where-Object inPublishedDeps)
    $expected = @($deps.libraries.Keys | Where-Object { $deps.libraries[$_].type -eq 'package' })
    if (!$expected.Count -or (Compare-Object $expected $published.package)) { throw 'Incomplete package credits.' }
    foreach ($row in $published) {
        if ($deps.libraries[$row.package].sha512 -cne "sha512-$($row.sha512)") { throw 'Mismatched dependency notice.' }
    }
    $native = Get-Content -LiteralPath "$destination/notices/native-assets.json" -Raw | ConvertFrom-Json
    if (!$native) { throw 'Missing native assets.' }
    foreach ($asset in $native) {
        if ((Get-FileHash -LiteralPath "$destination/$($asset.path)").Hash -ne $asset.sha256) { throw 'Native asset differs from inventory.' }
    }
    Write-Host "Checked package for $revision."
}

function New-IsolatedProcess([string]$command, [string[]]$arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new((Get-Command $command -CommandType Application | Select-Object -First 1).Source)
    $info.UseShellExecute = $false
    $info.WorkingDirectory = $root
    $info.Environment.Clear()
    foreach ($name in 'SystemRoot','PATH','PATHEXT','ComSpec','ProgramFiles','ProgramFiles(x86)','ProgramData','DOTNET_ROOT','PROCESSOR_ARCHITECTURE') {
        $value = [Environment]::GetEnvironmentVariable($name)
        if ($value) { $info.Environment[$name] = $value }
    }
    foreach ($name in 'TEMP','TMP','USERPROFILE','HOME','LOCALAPPDATA','APPDATA','DOTNET_CLI_HOME') {
        $info.Environment[$name] = "$root/profile"
    }
    $info.Environment['POWERSHELL_TELEMETRY_OPTOUT'] = '1'
    $info.Environment['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    foreach ($argument in $arguments) { $info.ArgumentList.Add($argument) }
    return $info
}

function Stop-RecoveryProcess($process) {
    try {
        if (!$process.HasExited) {
            $process.Kill($true)
            if (!$process.WaitForExit(10000)) { throw 'Recovery process did not exit.' }
        }
    } finally { $process.Dispose() }
}

function Invoke-RecoveryCommand([string]$command, [string[]]$arguments, [int]$expectedCode = 0) {
    $info = New-IsolatedProcess $command $arguments
    $info.RedirectStandardOutput = $true
    $process = [Diagnostics.Process]::Start($info)
    try {
        $output = $process.StandardOutput.ReadToEndAsync()
        if (!$process.WaitForExit(60000) -or !$output.Wait(5000)) { throw "$command timed out." }
        if ($process.ExitCode -ne $expectedCode) { throw "$command exited $($process.ExitCode), expected $expectedCode." }
        return $output.Result
    } finally { Stop-RecoveryProcess $process }
}

function Complete-Fixture([ValidateSet('original', 'restored')][string]$name) {
    # A killed test host can leave committed pages in its WAL. Finalize only
    # this synthetic database, before taking the read-only verification baseline.
    $checkpoint = @'
from contextlib import closing
from pathlib import Path
import sqlite3, sys
with closing(sqlite3.connect(Path(sys.argv[1]).as_uri() + '?mode=rw', uri=True)) as db:
    if db.execute('PRAGMA wal_checkpoint(TRUNCATE)').fetchone()[0] != 0:
        sys.exit('Synthetic database is still busy.')
'@
    $null = Invoke-RecoveryCommand python @('-I', '-c', $checkpoint, "$root/$name/jobs.sqlite")
}

function Get-TreeHashes([string]$directory) {
    foreach ($file in Get-ChildItem -LiteralPath $directory -File -Recurse -Force | Sort-Object FullName) {
        $relative = [IO.Path]::GetRelativePath($directory, $file.FullName)
        "$relative $($file.Length) $((Get-FileHash -LiteralPath $file.FullName).Hash)"
    }
}

function Assert-Tree([string[]]$expected, [string]$directory) {
    if (Compare-Object $expected @(Get-TreeHashes $directory) -CaseSensitive) { throw 'Stopped file set or bytes changed.' }
}

function Assert-Storage([string]$directory, [switch]$Backup, [switch]$Damaged) {
    $before = @(Get-TreeHashes $directory)
    $option = if ($Backup) { '--backup-directory' } else { '--data-directory' }
    $status = if ($Damaged) { 'findings' } else { 'clean' }
    $text = Invoke-RecoveryCommand dotnet @("$package/paprika.Api.dll", 'storage-check', $option, $directory, '--json') ([int]$Damaged.IsPresent)
    $result = ConvertFrom-Json -InputObject $text -NoEnumerate
    if ($result -is [array] -or $result.format -cne 'paprika-storage-check-1' -or
        $result.status -isnot [string] -or $result.status -cne $status) { throw "Expected storage-check status $status." }
    if ($Damaged) {
        if ($result.counts.changed -lt 1) { throw 'Changed bytes were not detected.' }
    } elseif ($CandidateRevision) {
        if ($result.counts.packets -lt 2 -or $result.counts.embeddedVerified -lt 2) { throw 'Insufficient packet or embedded PDF coverage.' }
        if ($Backup -and $result.counts.backupVerified -ne $before.Count - 1) { throw 'Incomplete backup coverage.' }
    }
    Assert-Tree $before $directory
    Write-Host "storage-check $option returned $status without changing files."
}
