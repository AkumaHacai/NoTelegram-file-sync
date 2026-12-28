# Run on an interactive Windows runner after desktop/build.ps1.
param([string]$OutputPath=(Join-Path $PSScriptRoot '../desktop/out'))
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
Test-NoTFSLifetime @('--smoke-test','--lifetime-test') 'running and queued work stopped'
Test-NoTFSLifetime @('--smoke-test','--lifetime-test','--background-check') 'PASS manual cancel wins over quit'
