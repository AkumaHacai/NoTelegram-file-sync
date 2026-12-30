#Requires -Version 7.2
# Read the log from a real upgrade. On admin-only runners even the old DTF
# host could unpack next to the MSI module in the Windows Installer cache.
param([Parameter(Mandatory)][string]$Log)
$ErrorActionPreference='Stop'
$entries = Select-String -LiteralPath $Log -Pattern @(
    'Doing action: NoTFSCheckOwners\s*$',
    'SFXCA: Extracting custom action to temporary directory: (.+)$',
    'Doing action: InstallInitialize\s*$'
)
$guard = $entries | Where-Object Line -Match 'Doing action: NoTFSCheckOwners' | Select-Object -First 1
$begin = $entries | Where-Object Line -Match 'Doing action: InstallInitialize' | Select-Object -First 1
$unpack = $entries | Where-Object {
    $_.LineNumber -gt $guard.LineNumber -and $_.LineNumber -lt $begin.LineNumber -and
    $_.Line -match 'SFXCA: Extracting custom action'
} | Select-Object -First 1
if (!$guard -or !$begin -or !$unpack) { throw 'Upgrade guard did not run before the transaction' }

$folder = $unpack.Matches[0].Groups[1].Value.Trim().TrimEnd('\')
if (![IO.Path]::IsPathFullyQualified($folder) -or $folder -match '\.tmp-\d+$') {
    throw 'The DTF host still relies on creating a directory next to the MSI module'
}
$systemCache = Join-Path $env:SystemRoot 'Installer'
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
$admin = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (!$admin -and [IO.Path]::GetDirectoryName($folder) -eq $systemCache) {
    throw 'Per-user upgrade attempted to unpack its guard into the system cache'
}
Write-Host "PASS independent upgrade guard directory before InstallInitialize (administrator=$admin)"
