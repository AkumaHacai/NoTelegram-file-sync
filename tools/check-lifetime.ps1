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
        throw "Lifetime test failed while checking $Expected (exit $($test.ExitCode))"
    }
}
if($ExpectUnavailableTray) {
    Test-NoTFSLifetime @('--smoke-test','--lifetime-test','--expect-unavailable-tray') 'login works without background'
    if((Get-Content -LiteralPath $log) -notcontains 'Tray NIM_ADD failed, status=-2147467259') {
        throw 'WinUI did not reproduce the system tray rejection'
    }
} else {
    Test-NoTFSLifetime @('--smoke-test','--lifetime-test') 'running and queued work stopped'
    $handoff=Get-Content -LiteralPath $log
    if($handoff -notcontains 'tray survives a failed update and opens its menu without showing the main window') {
        throw 'Missing notification area recovery check'
    }
    if($handoff -notcontains 'Tray XAML detached before window close' -or
       $handoff -notcontains 'live tray menu opened before update' -or
       $handoff -notcontains 'tray window released before main Closed' -or
       $handoff -notcontains 'updater released the live tray menu' -or
       $handoff -notcontains 'update handoff reached Closed with background enabled') {
        throw 'Wrong window shutdown order during update handoff'
    }
}
Test-NoTFSLifetime @('--smoke-test','--lifetime-test','--background-check') 'PASS manual cancel wins over quit'
