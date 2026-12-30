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
function Test-Updater([string]$case,[string]$properties) {
    if ((Invoke-Package i $old '/qn /norestart') -ne 0) {throw 'Cannot install stable'}
    if ((Get-Item $dll).VersionInfo.ProductVersion -notlike '0.9.4+96ee08b*') {throw 'Unexpected source'}
    $oldHash=(Get-FileHash $dll).Hash
    $ready="$env:RUNNER_TEMP\$case.ready"
    $env:QA_HIDDEN='1'
    $owner=Start-Process $exe -ArgumentList "`"$ready`"" -PassThru -WindowStyle Hidden
    try {
        $clock=[Diagnostics.Stopwatch]::StartNew()
        while (!(Test-Path $ready)) {
            if ($owner.HasExited -or $clock.Elapsed.TotalSeconds -gt 12) {throw 'No open handle'}
            Start-Sleep -Milliseconds 100
        }
        try {
            $file=[IO.File]::Open($dll,'Open','ReadWrite','None')
            $file.Dispose()
            throw 'Test lock missing'
        } catch [IO.IOException] {Write-Host "LOCK $case confirmed"}
        $code=Invoke-Package i $new "/passive /norestart $properties /l*v $case.log"
        $changed=(Get-FileHash $dll).Hash -ne $oldHash
        $gone=$owner.HasExited
        Write-Host "PASSIVE $case result=$code editorClosed=$gone binaryChanged=$changed"
        Get-Content "$case.log" | Where-Object {$_ -match 'MainEngineThread is returning|RESTART MANAGER.*shut|^Property\(S\): (REBOOT |ReplacedInUseFiles|REINSTALLMODE|MSIRESTARTMANAGERCONTROL)|Doing action: RemoveExistingProducts|NoTFS guard'} | ForEach-Object {Write-Host $_}
    } finally {
        Set-Content -LiteralPath "$ready.done" 'close'
        if (!$owner.WaitForExit(6000)) {throw 'Test editor did not release its file'}
    }
    $current=if ($code -in 0,3010) {$new} elseif ($code -in 1602,1603) {$old} else { throw "Unexpected exit $code" }
    if ((Invoke-Package x $current '/qn /norestart') -ne 0 -or (Test-Path $dll)) {throw 'Cleanup failed'}
}
Test-Updater 'normal' ''
Test-Updater 'forced' 'REINSTALLMODE=amus'
Test-Updater 'explicit' 'REINSTALLMODE=amus MSIRESTARTMANAGERCONTROL=DisableShutdown'
