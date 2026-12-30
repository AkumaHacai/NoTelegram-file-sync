#Requires -Version 7.2
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/msi-version.ps1"

foreach ($version in '0.8.0','0.9.0','0.9.1','0.9.2','0.9.3','0.9.4','0.9.5','0.9.6','0.9.7','0.10.0','1.0.0','1.0.1','1.1.0') {
    $previous = if ($version -in '0.8.0','0.9.0') { [version]$version } else { [version]'0.0.0' }
    foreach ($suffix in 'pre.1','pre.2','pre.3','pre.10','pre.98','') {
        $current = [version](Get-NoTFSMsiVersion $version $suffix)
        if ($current -le $previous) { throw "Non-increasing MSI version $previous -> $current" }
        $previous = $current
    }
    $next = ([version]$version).Build + 1
    $v = "$(([version]$version).ToString(2)).$next"
    if ([version](Get-NoTFSMsiVersion $v 'pre.1') -le $previous) { throw "Patch upgrade to $v failed" }
}
foreach ($invalid in '0.9','0.9.1.0','009.1.0','256.0.0','1.256.0','0.9.655','invalid') {
    try { Get-NoTFSMsiVersion $invalid 'pre.1' } catch { continue }
    throw "Accepted malformed or out-of-range version $invalid"
}
foreach ($suffix in 'pre.0','pre.01','Pre.1','rc.5','pre.99','pre.100','-pre.1','pre.1.2') {
    try { Get-NoTFSMsiVersion '1.0.0' $suffix } catch { continue }
    throw "Accepted malformed or out-of-range suffix $suffix"
}
if ((Get-NoTFSMsiVersion '0.9.0' 'pre.2') -cne '0.9.2' -or
    (Get-NoTFSMsiVersion '0.9.0' 'pre.3') -cne '0.9.3' -or
    (Get-NoTFSMsiVersion '0.9.0' '') -cne '0.9.99' -or
    (Get-NoTFSMsiVersion '0.9.1' '') -cne '0.9.199' -or
    (Get-NoTFSMsiVersion '0.9.2' '') -cne '0.9.299' -or
    (Get-NoTFSMsiVersion '0.9.3' 'pre.1') -cne '0.9.301' -or
    (Get-NoTFSMsiVersion '0.9.3' '') -cne '0.9.399' -or
    (Get-NoTFSMsiVersion '0.9.4' '') -cne '0.9.499' -or
    (Get-NoTFSMsiVersion '0.9.5' 'pre.1') -cne '0.9.501' -or
    (Get-NoTFSMsiVersion '0.9.5' '') -cne '0.9.599' -or
    (Get-NoTFSMsiVersion '0.9.6' '') -cne '0.9.699' -or
    (Get-NoTFSMsiVersion '0.9.7' '') -cne '0.9.799' -or
    (Get-NoTFSMsiVersion '1.0.1' 'pre.1') -cne '1.0.101') { throw 'MSI mapping drift' }
Write-Host 'PASS MSI preview, stable, patch, bounds and invalid versions'
