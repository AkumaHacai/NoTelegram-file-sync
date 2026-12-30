#Requires -Version 7.2
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/check-startup.ps1"

foreach ($case in @(
    @{ Code='exit 0'; Expected=''; Limit=10000 },
    @{ Code='exit 23'; Expected='WinUI startup exited with code 23'; Limit=10000 },
    @{ Code='Start-Sleep -Seconds 30'; Expected='WinUI startup timed out after 150 ms'; Limit=150 }
)) {
    $test = Start-Process (Join-Path $PSHOME 'pwsh.exe') -WindowStyle Hidden -PassThru -ArgumentList @(
        '-NoProfile','-NonInteractive','-Command',$case.Code)
    $message = ''
    try { Wait-NoTFSStartup $test $case.Limit } catch { $message = $_.Exception.Message }
    if (!$test.HasExited -or $message -cne $case.Expected) { throw "Watchdog failed for $($case.Code): $message" }
    $test.Dispose()
}
Write-Host 'PASS WinUI startup watchdog distinguishes success, nonzero exit and timeout with cleanup'
