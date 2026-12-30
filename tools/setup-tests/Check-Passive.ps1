#Requires -Version 7.2
$ErrorActionPreference='Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true' -or $env:ARCH -notin 'x64','arm64') {
    throw 'Only use disposable Windows runners'
}
$install="$env:LOCALAPPDATA\Programs\NoTFS"
if ((Test-Path $install) -or (Test-Path "$env:LOCALAPPDATA\TFS-Desktop") -or (Get-Process TfsDesktop -ErrorAction SilentlyContinue)) {
    throw 'Expected empty installation and profile'
}
$old=(Get-Item stable/*.msi).FullName
$preview=(Get-Item preview/*.msi).FullName
$new=(Get-Item verify/*.msi).FullName
$dll="$install\TfsDesktop.dll"
$exe="$env:RUNNER_TEMP\PassiveEditor.exe"
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe "/out:$exe" /reference:System.Windows.Forms.dll (Join-Path $PSScriptRoot 'FixtureEditor.cs')
if ($LASTEXITCODE) {throw 'Cannot build test owner'}
function Invoke-Package([string]$action,[string]$msi,[string]$flags) {
    $job=Start-Process msiexec.exe -PassThru -WindowStyle Hidden -ArgumentList "/$action `"$msi`" $flags"
    if (!$job.WaitForExit(120000)) {throw 'Unexpected delay'}
    return $job.ExitCode
}
function Test-Updater([string]$case,[string]$flags) {
    if ((Get-Item $dll).VersionInfo.ProductVersion -notlike '0.9.4+96ee08b*') {throw 'Unexpected source'}
    $oldHash=(Get-FileHash $dll).Hash
    $ready="$env:RUNNER_TEMP\$case.ready"
    $app=$case -eq 'running'
    $baseline=$case -eq 'published'
    $retired=$case -eq 'retired' -or ($baseline -and $env:PRIOR -ne $env:ARCH)
    $env:QA_PREVIOUS=if ($retired) {'1'} else {'0'}
    $locked=if ($retired) {"$install\tdlib\libssl-3-x64.dll"} else {$dll}
    $before=(Get-FileHash $locked).Hash
    if ($app) {
        $owner=Start-Process "$install\TfsDesktop.exe" -PassThru -WindowStyle Hidden
    } else {
        $env:QA_HIDDEN='1'
        $owner=Start-Process $exe -ArgumentList "`"$ready`"" -PassThru -WindowStyle Hidden
    }
    try {
        $clock=[Diagnostics.Stopwatch]::StartNew()
        while ($true) {
            $owner.Refresh()
            if ($owner.HasExited -or $clock.Elapsed.TotalSeconds -gt 45) {throw 'No open handle'}
            if ($app -and $owner.MainWindowHandle -ne 0) {break}
            if (!$app -and (Test-Path $ready)) {break}
            Start-Sleep -Milliseconds 100
        }
        try {
            $file=[IO.File]::Open($locked,'Open','ReadWrite','None')
            $file.Dispose()
            throw 'Test lock missing'
        } catch [IO.IOException] {Write-Host "LOCK $case confirmed"}
        if ($baseline) {
            $code=Invoke-Package i $preview "$flags /l*v $case.log"
            $version=(Get-Item $dll).VersionInfo.ProductVersion
            Write-Host "BASELINE $case result=$code editorClosed=$($owner.HasExited) retired=$retired version=$version"
            if ($code -ne 0 -or $version -notlike '0.9.5-pre.1+ae62011*') {throw 'Unexpected baseline'}
            return
        }
        $code=Invoke-Package i $new "$flags /l*v $case.log"
        $changed=(Get-FileHash $dll).Hash -ne $oldHash -or (Get-FileHash $locked).Hash -ne $before
        $gone=$owner.HasExited
        Write-Host "PASSIVE $case result=$code editorClosed=$gone binaryChanged=$changed"
        Get-Content "$case.log" | Where-Object {$_ -match 'MainEngineThread is returning|RESTART MANAGER.*shut|^Property\(S\): (REBOOT |ReplacedInUseFiles|REINSTALLMODE|MSIRESTARTMANAGERCONTROL)|Doing action: RemoveExistingProducts|NoTFS guard'} | ForEach-Object {Write-Host $_}
        if ($changed -or $gone -or $code -ne 1603 -or
            !(Select-String -Quiet -SimpleMatch 'NoTFS guard: file in use' "$case.log") -or
            (Select-String -Quiet -SimpleMatch 'Doing action: RemoveExistingProducts' "$case.log")) {
            throw "Unexpected removal or exit during $case"
        }
    } finally {
        if ($app) {
            if (!$owner.HasExited) { [void]$owner.CloseMainWindow() }
        } else {
            Set-Content -LiteralPath "$ready.done" 'close'
        }
        if (!$owner.WaitForExit(22000)) {throw 'Test process did not release its file'}
    }
}
if ((Invoke-Package i $old '/qn /norestart') -ne 0) {throw 'Cannot install baseline'}
Test-Updater 'published' '/passive /norestart'
if ((Invoke-Package x $preview '/qn /norestart') -ne 0 -or (Test-Path $dll)) {throw 'Baseline cleanup failed'}
if ((Invoke-Package i $old '/qn /norestart') -ne 0) {throw 'Cannot install stable'}
Test-Updater 'normal' '/passive /norestart'
Test-Updater 'quiet' '/qn /norestart'
if ($env:PRIOR -ne $env:ARCH) {
    Test-Updater 'retired' '/passive /norestart'
} else {
    Test-Updater 'running' '/passive /norestart'
}
if ((Invoke-Package i $new '/passive /norestart /l*v retry.log') -ne 0) {throw 'Retry after release failed'}
$version=(Get-Item $dll).VersionInfo.ProductVersion
if ($version -cne "0.9.5-pre.1+$env:CHECK_SHA") {throw 'Wrong build after retry'}
if (!(Test-Path "$install\tdlib\libssl-3-$env:ARCH.dll")) {throw 'Wrong native library'}
if ($env:PRIOR -ne $env:ARCH -and (Test-Path "$install\tdlib\libssl-3-$env:PRIOR.dll")) {throw 'Retired DLL left behind'}
Write-Host "PASS unlocked /passive retry from 0.9.4 to $version"
if ((Invoke-Package x $new '/qn /norestart') -ne 0 -or (Test-Path $dll)) {throw 'Cleanup failed'}
Write-Host 'PASS passive update cleanup'
