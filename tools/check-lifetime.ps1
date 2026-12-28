# Run on an interactive Windows runner after desktop/build.ps1.
param([string]$OutputPath=(Join-Path $PSScriptRoot '../desktop/out'),[switch]$ExpectUnavailableTray)
$ErrorActionPreference='Stop'
$exe=Join-Path $OutputPath 'TfsDesktop.exe'
$log=Join-Path $OutputPath 'lifetime-test.log'
function Test-NoTFSLifetime([string[]]$Arguments,[string]$Expected) {
    $test=Start-Process -FilePath $exe -ArgumentList $Arguments -PassThru -WindowStyle Hidden
    if(!$test.WaitForExit(45000)) {
        $test.Kill($true)
        throw "Timed out waiting for $Expected"
    }
    $lines=Get-Content -LiteralPath $log
    $lines
    if($test.ExitCode -ne 0 -or $Expected -notin $lines -or ($lines -match '^FAIL ')) {
        throw "Lifetime test failed while checking $Expected"
    }
}
if($ExpectUnavailableTray) {
    Test-NoTFSLifetime @('--smoke-test','--lifetime-test','--expect-unavailable-tray') 'login works without background'
    if((Get-Content -LiteralPath $log) -notcontains 'Tray NIM_ADD failed, status=-2147467259') {
        throw 'WinUI did not reproduce the system tray rejection'
    }
} else {
    Test-NoTFSLifetime @('--smoke-test','--lifetime-test') 'running and queued work stopped'
    if((Get-Content -LiteralPath $log) -notcontains 'update handoff reached Closed with background enabled') {
        throw 'Update handoff did not reach Closed'
    }
}
Test-NoTFSLifetime @('--smoke-test','--lifetime-test','--background-check') 'PASS manual cancel wins over quit'
