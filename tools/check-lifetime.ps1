# Run on an interactive Windows runner after desktop/build.ps1.
param([string]$OutputPath=(Join-Path $PSScriptRoot '../desktop/out'))
$ErrorActionPreference='Stop'
$exe=Join-Path $OutputPath 'TfsDesktop.exe'
$log=Join-Path $OutputPath 'lifetime-test.log'
$test=Start-Process -FilePath $exe -ArgumentList '--smoke-test','--lifetime-test' -PassThru -WindowStyle Hidden
if(!$test.WaitForExit(30000)) {
    $test.Kill($true)
    throw 'Lifetime test timed out.'
}
$lines=Get-Content -LiteralPath $log
$lines
if($test.ExitCode -ne 0 -or 'running and queued work stopped' -notin $lines) {
    throw 'Lifetime test failed.'
}
