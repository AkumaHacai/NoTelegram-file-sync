#Requires -Version 7.2
# UI Automation against a real full-UI Windows Installer process. Never run on a developer PC.
using namespace System.Windows.Automation
param(
    [Parameter(Mandatory)][string]$Package,
    [Parameter(Mandatory)][ValidateSet('WelcomeCancel','CopyCancel','Install','InUse','Repair','Newer','Open')][string]$Scenario
)
$ErrorActionPreference='Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true' -or !$env:NOTFS_QA) {
    throw 'Requires a disposable GitHub-hosted desktop'
}
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$root=[AutomationElement]::RootElement
$labels=@{}
foreach ($line in Get-Content -LiteralPath "$PSScriptRoot/../setup/Labels.txt") {
    $parts=$line.Split('|')
    $labels[$parts[0]]=$parts[1..4]
}
function Find-NoTFSItem($scope, [string]$id, [TreeScope]$tree=[TreeScope]::Descendants) {
    $scope.FindFirst($tree,[PropertyCondition]::new([AutomationElement]::AutomationIdProperty,$id))
}
function Wait-NoTFSControl([scriptblock]$check,[string]$state,[int]$seconds=90) {
    $clock=[Diagnostics.Stopwatch]::StartNew()
    do {
        try {
            $result=& $check
            if ($result) { return $result }
        } catch [ElementNotAvailableException] { }
        if ($client -and $client.HasExited) { throw "MSI exited during $state, code $($client.ExitCode)" }
        Start-Sleep -Milliseconds 50
    } while ($clock.Elapsed.TotalSeconds -lt $seconds)
    throw "Timeout waiting for $state"
}
function Get-NoTFSControl([string]$id,[string]$key) {
    Wait-NoTFSControl {
        $element=Find-NoTFSItem $wizard $id
        if ($element -and $element.Current.IsEnabled -and !$element.Current.IsOffscreen -and
            (!$key -or $element.Current.Name -in $labels[$key])) { $element }
    } "$id ($key)"
}
function Invoke-NoTFSButton($button) {
    Write-Host "Invoke $($button.Current.AutomationId) $($button.Current.Name)"
    $button.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
}
function Wait-NoTFSApp {
    $exe="$env:LOCALAPPDATA\Programs\NoTFS\TfsDesktop.exe"
    Wait-NoTFSControl {
        Get-Process -Name TfsDesktop -ErrorAction SilentlyContinue |
            Where-Object { $_.Path -eq $exe -and $_.MainWindowHandle -ne 0 }
    } 'installed NoTFS window'
}
function Wait-NoTFSFileCopy {
    # InstallFiles during script generation is too early. Wait for a real
    # FileCopy operation in the flushed execute log, after removal has begun.
    $reader=[IO.StreamReader]::new([IO.File]::Open($log,'Open','Read','ReadWrite,Delete'))
    try {
        $tail=''
        # Flushing each record slows down the old product's uninstall on hosted disks.
        $deadline=[DateTime]::UtcNow.AddMinutes(4)
        do {
            $tail+=$reader.ReadToEnd()
            if ($tail.Contains('Executing op: FileCopy(')) { Write-Host 'Observed execution of FileCopy'; return }
            if ($tail.Length -gt 100) { $tail=$tail.Substring($tail.Length-100) }
            Start-Sleep -Milliseconds 10
        } while (!$client.HasExited -and [DateTime]::UtcNow -lt $deadline)
        throw 'Install did not reach actual file copying'
    } finally { $reader.Dispose() }
}
function Stop-NoTFSFixture {
    if (!$tray) {
        if (!$holder.CloseMainWindow()) { throw 'No foreground fixture window' }
    } else {
        # Dispatch the notification icon's right-button release to our own test
        # window, then invoke the visible Quit action via UI Automation.
        Add-Type -Namespace NoTFSFixture -Name Tray -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool PostMessageW(System.IntPtr hwnd,uint msg,System.UIntPtr id,System.IntPtr action);
'@
        if (![NoTFSFixture.Tray]::PostMessageW($handle,0x805b,1,0x205)) { throw 'Tray callback was not delivered' }
        $quit=Wait-NoTFSControl {
            $owned=$root.FindAll([TreeScope]::Children,[PropertyCondition]::new(
                [AutomationElement]::ProcessIdProperty,$holder.Id))
            foreach ($top in $owned) {
                $item=Find-NoTFSItem $top 'TrayQuit'
                if ($item -and !$item.Current.IsOffscreen) { return $item }
            }
        } 'Quit from the running tray'
        Invoke-NoTFSButton $quit
    }
    if (!$holder.WaitForExit(15000) -or $holder.ExitCode) { throw 'Installed NoTFS did not quit normally' }
}

$client=$holder=$wizard=$null
$tray=$Scenario -eq 'InUse' -and $env:INITIAL_TRAY -eq '0'
$log=Join-Path $env:NOTFS_QA "full-$Scenario.log"
$expected=switch ($Scenario) { 'CopyCancel' {1602} 'WelcomeCancel' {1602} 'Newer' {1603} default {0} }
try {
    if ($Scenario -in 'InUse','Open' -and (Get-Process TfsDesktop -ErrorAction SilentlyContinue)) {
        throw 'Unexpected NoTFS instance before UI launch'
    }
    if ($Scenario -eq 'InUse') {
        if ($tray) {
            $settings=[Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Software\NoTFS')
            if ($null -ne $settings.GetValue('Background')) { throw 'Unexpected background setting' }
            $settings.SetValue('Background',1,[Microsoft.Win32.RegistryValueKind]::DWord)
        }
        $exe="$env:LOCALAPPDATA\Programs\NoTFS\TfsDesktop.exe"
        $appProcess=Start-Process $exe -PassThru -WindowStyle Hidden
        $holder=Wait-NoTFSApp
        if ($holder.Id -ne $appProcess.Id) { throw 'Unexpected fixture process' }
        $handle=$holder.MainWindowHandle
        if ($tray) {
            if (!$holder.CloseMainWindow()) { throw 'Could not close the window to the tray' }
            Start-Sleep -Milliseconds 600
            $holder.Refresh()
            if ($holder.HasExited -or $holder.MainWindowHandle -ne 0) { throw 'Closing did not hide to tray' }
        }
        Write-Host "Running installed NoTFS during upgrade, tray=$tray"
    }
    $options=if ($Scenario -eq 'CopyCancel') { '/l*v!' } else { '/l*v' }
    $client=Start-Process msiexec.exe -PassThru -ArgumentList "/i `"$Package`" /norestart $options `"$log`""
    $wizard=Wait-NoTFSControl { Find-NoTFSItem $root 'NoTFSSetup' ([TreeScope]::Children) } 'embedded WPF wizard'
    $owner=Get-Process -Id $wizard.Current.ProcessId
    if ($owner.Name -ne 'msiexec' -or $owner.SessionId -ne $client.SessionId -or
        $wizard.Current.Name -notin $labels.Title) { throw 'Unexpected installer window' }
    $action=if ($Scenario -eq 'Repair') { 'Repair' } else { 'Install' }
    $primary=Get-NoTFSControl 'Primary' $action
    $secondary=Get-NoTFSControl 'Secondary' 'Cancel'
    if ($Scenario -eq 'WelcomeCancel') {
        Invoke-NoTFSButton $secondary
    } else {
        Invoke-NoTFSButton $primary
        if ($Scenario -eq 'CopyCancel') {
            Wait-NoTFSFileCopy
            Invoke-NoTFSButton $secondary
            $null=Get-NoTFSControl 'Heading' 'Confirm'
            Invoke-NoTFSButton (Get-NoTFSControl 'Secondary' 'Stop')
        }
        if ($Scenario -eq 'InUse') {
            $null=Get-NoTFSControl 'Heading' 'InUse'
            $names=Get-NoTFSControl 'Owners' ''
            if ($names.Current.Name -notmatch 'NoTFS' -or (Get-NoTFSControl 'Detail' '').Current.Name -notin $labels.Tray) {
                throw 'No tray exit guidance for the installed application'
            }
            Stop-NoTFSFixture
            Invoke-NoTFSButton (Get-NoTFSControl 'Primary' 'Retry')
        }
        $final=switch ($Scenario) { 'CopyCancel' {'Canceled'} 'Newer' {'Newer'} 'Repair' {'Repaired'} default {'Done'} }
        $null=Get-NoTFSControl 'Heading' $final
        if ($Scenario -eq 'Open') { Invoke-NoTFSButton (Get-NoTFSControl 'Primary' 'Open') }
        else { Invoke-NoTFSButton (Get-NoTFSControl 'Secondary' 'Close') }
    }
    if (!$client.WaitForExit(45000) -or $client.ExitCode -ne $expected) {
        throw "Expected MSI result $expected for $Scenario, got $($client.ExitCode)"
    }
    if (Select-String -Quiet -SimpleMatch 'InitializeEmbeddedUI requested an invalid value' -LiteralPath $log) {
        throw 'Windows Installer rejected the embedded UI level'
    }
    $client=$null
    if ($Scenario -eq 'Open') {
        $app=Wait-NoTFSApp
        if (!$app.CloseMainWindow() -or !$app.WaitForExit(20000) -or $app.ExitCode) { throw 'Failed to close launched client' }
    }
    Write-Host "PASS full MSI $Scenario ($expected) on $env:ARCH"
} catch {
    if ($wizard) {
        foreach ($id in 'Heading','ActionText','Percent','Primary','Secondary','Detail','Owners') {
            try { Write-Host "$id $((Find-NoTFSItem $wizard $id).Current.Name)" } catch {}
        }
    }
    if (Test-Path -LiteralPath $log) {
        Select-String -Path $log -Pattern 'EmbeddedUI|SFXCA|Return value 3|Error [0-9]{4}|InstallInitialize|RemoveExistingProducts|FilesInUse|Action (start|ended).*InstallFiles|MainEngineThread' |
            Select-Object -Last 35 | ForEach-Object { Write-Host $_.Line }
    }
    throw
} finally {
    if ($settings) { $settings.DeleteValue('Background',$false); $settings.Dispose() }
}
