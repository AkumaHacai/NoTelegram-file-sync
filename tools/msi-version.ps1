# Windows Installer compares three numeric fields only. Reserve the last
# two decimal digits of the build number for previews 1..98 and final 99.
# This sorts after the legacy 0.8.0 and 0.9.0 previews with build number 0.
function Get-NoTFSMsiVersion([string]$Version, [string]$Suffix) {
    if ($Version -cnotmatch '^(0|[1-9][0-9]{0,2})\.(0|[1-9][0-9]{0,2})\.(0|[1-9][0-9]{0,2})\z') {
        throw "Expected X.Y.Z, got $Version"
    }
    $v = [version]$Version
    if ($v.Major -gt 255 -or $v.Minor -gt 255 -or $v.Build -gt 654) {
        throw "Version $Version exceeds the NoTFS MSI version range"
    }
    $sequence = 99
    if ($Suffix) {
        if ($Suffix -cnotmatch '^pre\.([1-9][0-9]?)\z' -or [int]$Matches[1] -ge 99) {
            throw "Expected pre.1 through pre.98, got $Suffix"
        }
        $sequence = [int]$Matches[1]
    }
    "$($v.Major).$($v.Minor).$($v.Build * 100 + $sequence)"
}
