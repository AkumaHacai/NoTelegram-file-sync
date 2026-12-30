#Requires -Version 7.2
# Read the compiled database. WiX defaults have changed the rollback boundary before.
param([Parameter(Mandatory)][string]$Path,[Parameter(Mandatory)][string]$Version)
$ErrorActionPreference='Stop'
$installer=New-Object -ComObject WindowsInstaller.Installer
$db=$installer.OpenDatabase((Get-Item -LiteralPath $Path).FullName,0)
$policy=@{}
$view=$db.OpenView('SELECT `Property`, `Value` FROM `Property`')
try {
    $view.Execute()
    while ($row=$view.Fetch()) { $policy[$row.StringData(1)]=$row.StringData(2) }
} finally { $view.Close() }
if ($policy.REBOOT -cne 'ReallySuppress' -or $policy.MSIRESTARTMANAGERCONTROL -cne 'DisableShutdown') {
    throw 'The package must prevent automatic reboots and application shutdown'
}
Write-Host 'PASS MSI defaults suppress restarts and automatic file owner shutdown'
if ($policy.REINSTALLMODE -cne 'amus') { throw 'Check same-version file owners before removing the old product' }
Write-Host 'PASS all packaged files are included in repair and upgrade lock detection'
$sequence=@{}
$view=$db.OpenView('SELECT `Action`, `Sequence` FROM `InstallExecuteSequence`')
try {
    $view.Execute()
    while($row=$view.Fetch()) { $sequence[$row.StringData(1)]=[int]$row.StringData(2) }
} finally { $view.Close() }
$remove=$sequence.RemoveExistingProducts
if (!$sequence.InstallInitialize -or !$remove -or !$sequence.InstallFiles -or
    $sequence.InstallInitialize -ge $remove -or $remove -ge $sequence.InstallFiles) {
    throw "Unsafe MSI upgrade order: InstallInitialize=$($sequence.InstallInitialize) RemoveExistingProducts=$remove InstallFiles=$($sequence.InstallFiles)"
}
$view=$db.OpenView('SELECT `VersionMax`, `Attributes`, `ActionProperty` FROM `Upgrade`')
$inclusive=$false
try {
    $view.Execute()
    while($row=$view.Fetch()) {
        if ($row.StringData(3) -eq 'WIX_UPGRADE_DETECTED' -and $row.StringData(1) -ceq $Version -and
            ([int]$row.StringData(2) -band 0x202) -eq 0x200) { $inclusive=$true }
    }
} finally { $view.Close() }
if (!$inclusive) { throw "The upgrade must replace a second MSI with version $Version" }
Write-Host "PASS transactional removal $($sequence.InstallInitialize) < $remove < $($sequence.InstallFiles), inclusive upgrade to $Version"
