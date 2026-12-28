# Side-by-side isolated smoke windows. No Telegram profile or account cache.
param([string]$OutputPath=(Join-Path $PSScriptRoot '../desktop/out'))
$ErrorActionPreference='Stop'
$exe=Join-Path $OutputPath 'TfsDesktop.exe'
$tests=@{}
try {
    foreach ($state in 'open','hidden') {
        $tests[$state]=Start-Process -FilePath $exe -ArgumentList '--smoke-test',"--idle-$state" -PassThru -WindowStyle Hidden
    }
    foreach ($state in 'open','hidden') {
        $test=$tests[$state]
        if(!$test.WaitForExit(660000) -or $test.ExitCode -ne 0) { throw "Idle test failed ($state)" }
        $log=Get-Content -LiteralPath (Join-Path $OutputPath "idle-$state.log")
        if(!($log -match '^minute=10 ')) { throw "Missing idle data ($state)" }
        "$state PID $($test.Id)"
        $log
    }
} finally {
    foreach($test in $tests.Values) { if(!$test.HasExited) { $test.Kill($true) } }
}
