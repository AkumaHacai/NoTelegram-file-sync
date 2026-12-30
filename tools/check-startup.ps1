# Run only the synthetic startup checks. A timeout must not leave the app locking the package.
function Wait-NoTFSStartup([Diagnostics.Process]$Process, [int]$Milliseconds) {
    if (!$Process.WaitForExit($Milliseconds)) {
        if (!$Process.HasExited) { $Process.Kill($true) }
        $Process.WaitForExit()
        throw "WinUI startup timed out after $Milliseconds ms"
    }
    if ($Process.ExitCode -ne 0) { throw "WinUI startup exited with code $($Process.ExitCode)" }
}

function Test-NoTFSStartup([string]$Folder, [switch]$PaneStress, [switch]$EmulatedX64) {
    $log = Join-Path $Folder 'startup-test.log'
    $arguments = @('--smoke-test')
    $budget = 45000
    if ($PaneStress) { $arguments += '--pane-stress'; $budget = 120000 }
    # The smoke suite exercises all four languages and the offline sync scenarios.
    # Reserve extra time for x64 instruction translation, never for native launches.
    if ($EmulatedX64) {
        if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'Arm64' -or $PaneStress) {
            throw 'The emulation budget is only for the x64 smoke suite on ARM64'
        }
        $budget = 150000
    }
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    $test = Start-Process -FilePath (Join-Path $Folder 'TfsDesktop.exe') -ArgumentList $arguments -PassThru -WindowStyle Hidden
    try {
        Wait-NoTFSStartup $test $budget
        $lines = Get-Content -LiteralPath $log -ErrorAction Stop
        if ($lines -notcontains 'Main window ready') { throw 'WinUI did not finish its startup checks' }
        Write-Host "PASS WinUI startup suite in $($elapsed.ElapsedMilliseconds) ms of $budget ms"
        if ($PaneStress) {
            $count = @($lines -eq 'Open chat pane survived a native window resize').Count
            if ($count -ne 50) { throw "Only $count of 50 pane resizes completed" }
            Write-Host "PASS $count narrow to wide resizes with the chat pane open"
        }
    } catch {
        Get-Content -LiteralPath $log -Tail 30 -ErrorAction SilentlyContinue |
            Where-Object { $_ -notlike 'Built-in labels *' } | Write-Host
        throw
    } finally { $test.Dispose() }
}
