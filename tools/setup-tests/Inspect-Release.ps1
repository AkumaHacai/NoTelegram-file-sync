#Requires -Version 7.2
using namespace System.Windows.Automation
param([switch]$OtherOwner,[switch]$NoShutdown)
$ErrorActionPreference='Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true' -or $env:ARCH -notin 'x64','arm64') {
    throw 'Only use disposable Windows runners'
}
. "$PSScriptRoot/Observe-Live.ps1"
$root=[AutomationElement]::RootElement
$qa=New-Item -ItemType Directory -Path "$env:RUNNER_TEMP/NoTFS-$([guid]::NewGuid().ToString('N'))"
$app="$env:LOCALAPPDATA\Programs\NoTFS"
$pkg=(Get-Item "v0.9.5-pre.1/NoTFS-0.9.5-win-$env:ARCH.msi").FullName
$earlier=(Get-Item "v0.9.4/NoTFS-0.9.4-win-$env:ARCH.msi").FullName
if (Test-Path $app) { throw 'Expected a clean runner' }

function Find-Element($scope,[string]$id,[TreeScope]$tree=[TreeScope]::Descendants) {
    $scope.FindFirst($tree,[PropertyCondition]::new([AutomationElement]::AutomationIdProperty,$id))
}
function Wait-Until([scriptblock]$test,[string]$label) {
    $watch=[Diagnostics.Stopwatch]::StartNew()
    do {
        try {
            $result=& $test
            if ($result) { return $result }
        } catch [ElementNotAvailableException] { }
        if ($client -and $client.HasExited) { throw "MSI exited during $label code $($client.ExitCode)" }
        Start-Sleep -Milliseconds 80
    } while ($watch.Elapsed.TotalSeconds -lt 100)
    throw "Timeout waiting for $label"
}
function Invoke-Control([string]$id) {
    $ctrl=Wait-Until {
        $el=Find-Element $wizard $id
        if ($el -and $el.Current.IsEnabled -and !$el.Current.IsOffscreen) { $el }
    } $id
    Write-Host "Invoke $id $($ctrl.Current.Name)"
    $ctrl.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
}
function Read-SetupLog([string]$file) {
    if (!(Test-Path $file)) {return}
    Get-Content $file | Where-Object {
        $_ -match '^Property\([CS]\): (REBOOT|REINSTALL|REINSTALLMODE|UILevel|MSIRESTARTMANAGERCONTROL|MsiSystemRebootPending|ReplacedInUseFiles) =' -or
        $_ -match 'MainEngineThread is returning|InstallValidate.*return value|Restart Manager.*(shut|restart|refus|files)|RESTART MANAGER.*(shut|restart|refus|files)|File: TfsDesktop.dll;'
    } | ForEach-Object { Write-Host $_ }
}
function Start-ReviewWizard([string]$scenario) {
    $log=Join-Path $qa.FullName "$scenario.log"
    # Double-click equivalent only on a fresh machine with no prior product.
    # All tests which intentionally hold files must suppress restarts.
    $flags=if ($scenario -eq 'Clean') { '' } else { '/norestart' }
    if ($NoShutdown) { $flags+=' MSIRESTARTMANAGERCONTROL=DisableShutdown' }
    $client=Start-Process msiexec.exe -PassThru -WindowStyle Hidden -ArgumentList "/i `"$pkg`" $flags /l*v `"$log`""
    $events=$null
    try {
        $wizard=Wait-Until {Find-Element $root 'NoTFSSetup' ([TreeScope]::Children)} 'wizard'
        if ((Get-Process -Id $wizard.Current.ProcessId).Name -ne 'msiexec') {throw 'Wrong window'}
        $events=[NoTFSProbe.Announcements]::new($wizard)
        Write-Host "Scenario $scenario on $env:ARCH, additional option '$flags'"
        Invoke-Control 'Primary'
        $noted=$false
        $timer=[Diagnostics.Stopwatch]::StartNew()
        do {
            $header=(Find-Element $wizard 'Heading').Current.Name
            if ($header -in 'NoTFS is installed','NoTFS repaired','Installation canceled','Could not install NoTFS') {break}
            if ($header -eq 'Files in use' -and !$noted) {
                $noted=$true
                Write-Host "OWNER prompt=$header owner=$((Find-Element $wizard 'Owners').Current.Name) helperExited=$($editor.HasExited)"
                if (!$editor.HasExited) {
                    Stop-TestEditor
                }
                Invoke-Control 'Primary'
            }
            if ($NoShutdown -and $timer.Elapsed.TotalSeconds -gt 45 -and !$editor.HasExited) {
                Write-Host "Releasing test lock after timeout at $header"
                Stop-TestEditor
            }
            if ($timer.Elapsed.TotalSeconds -gt 90) {throw "Wizard stalled: $header"}
            Start-Sleep -Milliseconds 80
        } while (!$client.HasExited)
        Start-Sleep -Milliseconds 900
        Write-Host "RESULT scenario=$scenario heading=[$header] liveEvents=$($events.Read()) ownerPrompt=$noted"
        $events.Dispose()
        $events=$null
        if ($scenario -eq 'OtherOwner') {Write-Host "EDITOR exited=$($editor.HasExited) prompted=$noted"}
        Invoke-Control 'Secondary'
        if (!$client.WaitForExit(30000)) {throw 'Wizard did not exit'}
        Write-Host "MSI EXIT $scenario $($client.ExitCode)"
        if ($client.ExitCode -notin 0,3010) {throw "Unexpected installer result $($client.ExitCode)"}
    } finally {
        if ($events) {$events.Dispose()}
        Read-SetupLog $log
    }
}
function Stop-TestEditor {
    if (!$editor.HasExited) {
        Set-Content -LiteralPath "$ready.done" 'close'
        if (!$editor.WaitForExit(7000)) {throw 'Editor did not exit'}
    }
}
function Invoke-Silent([string]$action,[string]$package) {
    $job=Start-Process msiexec.exe -ArgumentList "/$action `"$package`" /qn /norestart" -WindowStyle Hidden -PassThru -Wait
    if ($job.ExitCode -notin 0,3010) {throw "Unexpected /$action result $($job.ExitCode)"}
}
$editor=$null
try {
    if ($OtherOwner) {
        Invoke-Silent i $earlier
        $exe="$qa\QAFileOwner.exe"
        $ready="$qa\ready.txt"
        $compiler="$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
        & $compiler /nologo /target:winexe "/out:$exe" /reference:System.Windows.Forms.dll (Join-Path $PSScriptRoot 'FixtureEditor.cs')
        if ($LASTEXITCODE) {throw 'Test editor build failed'}
        $style=if ($env:QA_HIDDEN -eq '1') { 'Hidden' } else { 'Normal' }
        $editor=Start-Process $exe -ArgumentList "`"$ready`"" -WindowStyle $style -PassThru
        $null=Wait-Until {
            $editor.Refresh()
            if ($editor.HasExited) {throw 'Editor failed'}
            if ($env:QA_HIDDEN -eq '1') {
                (Test-Path $ready) -and $editor.MainWindowHandle -eq 0
            } else {
                (Test-Path $ready) -and $editor.MainWindowHandle -ne 0 -and $editor.MainWindowTitle -eq 'QA File Owner'
            }
        } 'editor with a locked file'
        try {
            $exclusive=[IO.File]::Open("$app\TfsDesktop.dll",'Open','ReadWrite','None')
            $exclusive.Dispose()
            throw 'Test lock was not held'
        } catch [IO.IOException] {Write-Host "VERIFIED editor holds DLL, window=$($editor.MainWindowHandle -ne 0)"}
        Start-ReviewWizard OtherOwner
    } else {
        Start-ReviewWizard Clean
        $path="$app\TfsDesktop.dll"
        $other="$app\THIRD_PARTY_NOTICES.md"
        $version=[Diagnostics.FileVersionInfo]::GetVersionInfo($path).FileVersion
        $hash=(Get-FileHash $path).Hash
        $otherHash=(Get-FileHash $other).Hash
        $file=[IO.File]::Open($path,'Append','Write','None')
        try { $file.WriteByte(42) } finally { $file.Dispose() }
        $after=(Get-FileHash $path).Hash
        if ($after -eq $hash -or [Diagnostics.FileVersionInfo]::GetVersionInfo($path).FileVersion -ne $version) {throw 'Defect not injected'}
        Remove-Item -LiteralPath $other
        Write-Host "DEFECT version=$version before=$hash changed=$after absent=$(!(Test-Path $other))"
        Start-ReviewWizard Repair
        $result=(Get-FileHash $path).Hash
        $returned=(Test-Path $other) -and (Get-FileHash $other).Hash -eq $otherHash
        Write-Host "REPAIR restored=$($result -eq $hash) unchanged=$($result -eq $after) missingRestored=$returned actual=$result"
    }
} finally {
    if ($editor) { Stop-TestEditor }
    if (Test-Path "$app\TfsDesktop.exe") { Invoke-Silent x $pkg }
}
