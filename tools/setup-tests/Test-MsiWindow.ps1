#Requires -Version 7.2
# UI Automation against a real Windows Installer process. Never run on a developer PC.
using namespace System.Windows.Automation
param(
    [Parameter(Mandatory)][string]$Package,
    [Parameter(Mandatory)][ValidateSet('WelcomeCancel','CopyCancel','Install','BusyCancel','InUse','Repair','Newer','Open',
        'OwnerCancel','OwnerRetry','SameOwnerCancel','PassiveBusy','PassiveRetired','Update','UpdateFresh')][string]$Scenario,
    [ValidateRange(1,100000)][int]$AfterCopies=1
)
$ErrorActionPreference='Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true' -or !$env:NOTFS_QA) {
    throw 'Requires a disposable GitHub-hosted desktop'
}
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
if (!('NoTFSFixture.LiveHeading' -as [type])) {
    Add-Type -Path "$PSScriptRoot/LiveHeading.cs" -ReferencedAssemblies @(
        [AutomationElement].Assembly.Location, [AutomationElementIdentifiers].Assembly.Location)
}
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
$meter=[Collections.Generic.List[string]]::new()
function Get-NoTFSControl([string]$id,[string]$key) {
    Wait-NoTFSControl {
        # Record what the wizard actually shows during upgrades. A fast
        # install can skip a phase between polls, so exact ticks are tested in DTF.
        if ($key -eq 'Done') {
            $value=Find-NoTFSItem $wizard 'Percent'
            if ($value -and !$value.Current.IsOffscreen -and $value.Current.Name -match '^(\d+) %$') {
                $number=[int]$Matches[1]
                if ($number -gt 99) { throw 'Progress reached 100 before success' }
                $step=(Find-NoTFSItem $wizard 'ActionText').Current.Name
                $sample=if ($step -in $labels.Copy) { "copy=$number" } else { "$number" }
                if (!$meter.Count -or $meter[-1] -ne $sample) { $meter.Add($sample) }
            }
        }
        $element=Find-NoTFSItem $wizard $id
        if ($element -and $element.Current.IsEnabled -and !$element.Current.IsOffscreen -and
            (!$key -or $element.Current.Name -in $labels[$key])) { $element }
    } "$id ($key)"
}
function Read-NoTFSUpdate($wizard) {
    # The MSI host unloads the WPF AppDomain as soon as the update finishes.
    # Cache one UIA snapshot. Reading Current separately after FindAll can
    # yield default values from a detached button or an unloaded provider.
    $cache=[CacheRequest]::new()
    $cache.AutomationElementMode=[AutomationElementMode]::None
    $cache.TreeScope=[TreeScope]::Element
    foreach ($property in @([AutomationElement]::AutomationIdProperty,[AutomationElement]::NameProperty,
        [AutomationElement]::ControlTypeProperty,[AutomationElement]::IsOffscreenProperty,
        [AutomationElement]::BoundingRectangleProperty)) { $cache.Add($property) }
    $active=$cache.Activate()
    try { $items=$wizard.FindAll([TreeScope]::Descendants,[Condition]::TrueCondition) }
    finally { $active.Dispose() }
    $frame=@{}
    foreach ($item in $items) {
        $info=$item.Cached
        $box=$info.BoundingRectangle
        if ($info.IsOffscreen -or $box.IsEmpty -or $box.Width -le 0 -or $box.Height -le 0) { continue }
        if ($info.ControlType -eq [ControlType]::Button) {
            throw "Unexpected update button: $($info.AutomationId) $($info.Name) ($box)"
        }
        if ($info.AutomationId -in 'Heading','Percent','ActionText') {
            $frame[$info.AutomationId]=$info.Name
        }
    }
    $frame
}
function Invoke-NoTFSButton($button) {
    Write-Host "Invoke $($button.Current.AutomationId) $($button.Current.Name)"
    $button.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
}
function Confirm-NoTFSHeading([string]$key) {
    $name=(Get-NoTFSControl 'Heading' $key).Current.Name
    try { $null=Wait-NoTFSControl { $announcer.Last -ceq $name } "LiveRegionChanged ($key)" 6 }
    catch { Write-Host "Expected heading [$name], last announcement [$($announcer.Last)]"; throw }
    Write-Host "PASS LiveRegionChanged $Scenario $key"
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
        $marker='Executing op: FileCopy('
        $copies=0
        # Flushing each record slows down the old product's uninstall on hosted disks.
        $deadline=[DateTime]::UtcNow.AddMinutes(4)
        do {
            $tail+=$reader.ReadToEnd()
            # Keep just the unmatched suffix so split records count exactly once.
            $records=[regex]::Matches($tail,[regex]::Escape($marker))
            if ($records.Count) {
                $copies+=$records.Count
                $tail=$tail.Substring($records[-1].Index+$marker.Length)
            }
            if ($copies -ge $AfterCopies) {
                $phase=(Find-NoTFSItem $wizard 'ActionText').Current.Name
                $percent=(Find-NoTFSItem $wizard 'Percent').Current.Name
                Write-Host "Observed execution of FileCopy, count=$copies threshold=$AfterCopies, UI $phase $percent"
                return
            }
            if ($tail.Length -ge $marker.Length) { $tail=$tail.Substring($tail.Length-$marker.Length+1) }
            Start-Sleep -Milliseconds 10
        } while (!$client.HasExited -and [DateTime]::UtcNow -lt $deadline)
        throw "Only $copies copy operations observed, expected at least $AfterCopies"
    } finally { $reader.Dispose() }
}
function Invoke-NoTFSExplorerClick($item,[bool]$right) {
    $bounds=$item.Current.BoundingRectangle
    if ($bounds.IsEmpty -or $bounds.Width -lt 2 -or $bounds.Height -lt 2) { return $false }
    $point=[Windows.Point]::new([int]($bounds.Left+$bounds.Width/2),[int]($bounds.Top+$bounds.Height/2))
    if (![NoTFSFixture.Tray]::SetCursorPos($point.X,$point.Y)) { return $false }
    # Recheck after moving. An animation, tooltip or another window may
    # cover the element. Do not send mouse input to anything else.
    $hit=[AutomationElement]::FromPoint($point)
    for ($i=0; $hit -and $i -lt 4; $i++) {
        if ($hit.Current.ProcessId -ne $item.Current.ProcessId) { return $false }
        # A XAML overflow window sometimes answers the hit test for its children.
        # Require the exact rectangle registered for this client's HWND and ID,
        # in addition to the name and the Explorer owner checked by the caller.
        if ([Automation]::Compare($item,$hit) -or ($right -and
            $hit.Current.ClassName -in 'TopLevelWindowForOverflowXamlIsland','NotifyIconOverflowWindow' -and
            [NoTFSFixture.Tray]::Matches($handle,$bounds.Left,$bounds.Top,$bounds.Right,$bounds.Bottom))) {
            $down=if ($right) { 8 } else { 2 }
            [NoTFSFixture.Tray]::mouse_event($down,0,0,0,0)
            [NoTFSFixture.Tray]::mouse_event($down*2,0,0,0,0)
            return $true
        }
        $hit=[TreeWalker]::ControlViewWalker.GetParent($hit)
    }
    return $false
}
function Open-NoTFSNotification {
    # Restrict pointer input to the installed test icon or the taskbar
    # chevron in the same Explorer process on the hosted VM.
    # The taskbar and the overflow may be absent from UIA's desktop children.
    # Start at the native windows, then validate their owner before any input.
    $taskbar=[NoTFSFixture.Tray]::FindWindowW('Shell_TrayWnd',[IntPtr]::Zero)
    if ($taskbar -eq [IntPtr]::Zero) { return $false }
    $shell=[AutomationElement]::FromHandle($taskbar)
    if (!$shell -or (Get-Process -Id $shell.Current.ProcessId).Name -ne 'explorer') { return $false }
    $clock=[Diagnostics.Stopwatch]::StartNew()
    $lastClick=-3000
    $sawItem=$sawChevron=$sawOverflow=$usedPointer=$usedPattern=$false
    do {
        try {
            $open=$false
            $chevron=$null
            foreach ($class in 'Shell_TrayWnd','NotifyIconOverflowWindow','TopLevelWindowForOverflowXamlIsland') {
                $surfaceHwnd=[NoTFSFixture.Tray]::FindWindowW($class,[IntPtr]::Zero)
                if ($surfaceHwnd -eq [IntPtr]::Zero -or ![NoTFSFixture.Tray]::IsWindowVisible($surfaceHwnd)) { continue }
                $bar=[AutomationElement]::FromHandle($surfaceHwnd)
                if ($bar.Current.ProcessId -ne $shell.Current.ProcessId -or $bar.Current.IsOffscreen) { continue }
                if ($class -ne 'Shell_TrayWnd' -and !$bar.Current.BoundingRectangle.IsEmpty) { $open=$sawOverflow=$true }
                foreach ($item in $bar.FindAll([TreeScope]::Descendants,[Condition]::TrueCondition)) {
                    if ($item.Current.ProcessId -ne $shell.Current.ProcessId -or $item.Current.IsOffscreen) { continue }
                    $name=$item.Current.Name
                    if ($class -eq 'Shell_TrayWnd' -and $name -match '^(Show hidden icons|Notification ?Chevron)$') {
                        $sawChevron=$true
                        $chevron=$item
                    }
                    # Do not mistake the setup button on the taskbar for the tray icon.
                    if ($item.Current.ClassName -like '*TaskListButton*' -or $name -notmatch 'NoTFS') { continue }
                    $bounds=$item.Current.BoundingRectangle
                    if ($bounds.IsEmpty -or ![NoTFSFixture.Tray]::Matches($handle,$bounds.Left,$bounds.Top,$bounds.Right,$bounds.Bottom)) { continue }
                    $sawItem=$true
                    if (Invoke-NoTFSExplorerClick $item $true) {
                        Write-Host "Right-click on NoTFS in $class"
                        return $true
                    }
                }
            }
            if ($chevron -and !$open -and $clock.ElapsedMilliseconds-$lastClick -ge 3000) {
                # Some hosted desktops ignore pointer input on the chevron.
                # Use its accessibility action before the guarded pointer retry.
                $lastClick=$clock.ElapsedMilliseconds
                $pattern=$null
                if (!$usedPattern -and $chevron.TryGetCurrentPattern([InvokePattern]::Pattern,[ref]$pattern)) {
                    $pattern.Invoke()
                    $usedPattern=$true
                } elseif (!$usedPattern -and $chevron.TryGetCurrentPattern([TogglePattern]::Pattern,[ref]$pattern)) {
                    if ($pattern.Current.ToggleState -eq [ToggleState]::Off) { $pattern.Toggle() }
                    $usedPattern=$true
                } elseif (Invoke-NoTFSExplorerClick $chevron $false) {
                    $usedPointer=$true
                }
            }
        } catch [ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 250
    } while ($clock.ElapsedMilliseconds -lt 9500)
    Write-Host "Explorer tray availability: chevron=$sawChevron overflow=$sawOverflow icon=$sawItem pointer=$usedPointer pattern=$usedPattern"
    return $false
}
function Stop-NoTFSFixture {
    if (!$tray) {
        if (!$holder.CloseMainWindow()) { throw 'No foreground fixture window' }
    } else {
        # Some hosted shells accept NIM_ADD without exposing an interactive
        # taskbar. Distinguish an Explorer click from a callback-only check.
        Add-Type -Namespace NoTFSFixture -Name Tray -MemberDefinition @'
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
private struct IconId { public uint Size; public System.IntPtr Window; public uint Id; public System.Guid Guid; }
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
private struct IconRect { public int Left,Top,Right,Bottom; }
[System.Runtime.InteropServices.DllImport("shell32.dll")]
private static extern int Shell_NotifyIconGetRect(ref IconId id,out IconRect rect);
public static bool Matches(System.IntPtr hwnd,int x,int y,int right,int bottom) {
    var id=new IconId { Size=(uint)System.Runtime.InteropServices.Marshal.SizeOf<IconId>(),Window=hwnd,Id=1 };
    return Shell_NotifyIconGetRect(ref id,out var rect)==0 && x==rect.Left && y==rect.Top &&
        right==rect.Right && bottom==rect.Bottom;
}
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool SetCursorPos(int x, int y);
[System.Runtime.InteropServices.DllImport("user32.dll",CharSet=System.Runtime.InteropServices.CharSet.Unicode,ExactSpelling=true)]
public static extern System.IntPtr FindWindowW(string cls,System.IntPtr title);
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool IsWindowVisible(System.IntPtr hwnd);
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern void mouse_event(uint flags,uint x,uint y,uint data,System.UIntPtr info);
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool PostMessageW(System.IntPtr hwnd,uint msg,System.UIntPtr id,System.IntPtr action);
'@
        if (!(Open-NoTFSNotification)) {
            Write-Host 'No clickable Explorer icon exposed, testing right-button callback directly'
            if (![NoTFSFixture.Tray]::PostMessageW($handle,0x805b,1,0x205)) { throw 'Tray callback was not delivered' }
        }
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

$client=$holder=$wizard=$announcer=$editor=$null
$tray=$Scenario -eq 'InUse' -and $env:INITIAL_TRAY -eq '0'
$log=Join-Path $env:NOTFS_QA "full-$Scenario.log"
$expected=switch -Wildcard ($Scenario) { '*Cancel' {1602} 'Newer' {1603} default {0} }
try {
    if ($Scenario -in 'Update','UpdateFresh') {
        # The installed client already accepted this update. Do not send clicks or keystrokes.
        $client=Start-Process msiexec.exe -PassThru -ArgumentList "/i `"$Package`" /passive /norestart /l*v `"$log`""
        $wizard=Wait-NoTFSControl { Find-NoTFSItem $root 'NoTFSSetup' ([TreeScope]::Children) } 'passive setup'
        $owner=Get-Process -Id $wizard.Current.ProcessId
        if ($owner.Name -ne 'msiexec' -or $owner.SessionId -ne $client.SessionId) { throw 'Unexpected installer process' }
        $preparing=[Collections.Generic.HashSet[int]]::new()
        $copying=[Collections.Generic.HashSet[int]]::new()
        $clock=[Diagnostics.Stopwatch]::StartNew()
        do {
            try {
                $frame=Read-NoTFSUpdate $wizard
                if ($frame.Heading -in $labels.Updating -and $frame.Percent -match '^([0-9]{1,2}) %$') {
                    $number=[int]$Matches[1]
                    if ($meter.Count -and $number -lt [int]$meter[-1]) {
                        throw "Update progress moved backwards: $($meter -join ',') to $number"
                    }
                    if (!$meter.Count -or $meter[-1] -ne $Matches[1]) { $meter.Add($Matches[1]) }
                    $stage=$frame.ActionText
                    if ($stage -in $labels.Prepare -and $number -gt 0 -and $number -lt 50) { [void]$preparing.Add($number) }
                    if ($stage -in $labels.Copy -and $number -gt 0 -and $number -lt 99) { [void]$copying.Add($number) }
                }
            } catch [ElementNotAvailableException] { break }
            catch {
                # A final UIA read can cross AppDomain teardown on ARM64.
                # Accept AppDomainUnloaded or E_UNEXPECTED only on successful exit
                # after observing file copies. All stage assertions still apply.
                if ($_.Exception.GetBaseException().HResult -notin 0x80131014,0x8000ffff -or
                    $copying.Count -lt 2 -or !$client.WaitForExit(3000) -or $client.ExitCode -ne 0) { throw }
                break
            }
            if ($clock.Elapsed.TotalSeconds -gt 90) { throw 'Update did not close automatically' }
        } until ($client.WaitForExit(60))
        if (!$client.WaitForExit(15000) -or $client.ExitCode -ne 0 -or $meter.Count -lt 2 -or [int]$meter[-1] -le 50 -or
            (Select-String -Quiet -SimpleMatch 'InitializeEmbeddedUI requested an invalid value' -LiteralPath $log)) {
            throw "No visible update progress or MSI failed with code $($client.ExitCode)"
        }
        Write-Host "MSI progress $Scenario prepare=$($preparing -join ',') copy=$($copying -join ',')"
        # A monotonic bar can still freeze at 99% as soon as the old product is removed.
        if ($copying.Count -lt 2 -or ($Scenario -eq 'Update' -and ($preparing.Count -lt 2 -or
            !($copying | Where-Object { $_ -gt 50 }))) -or
            ($Scenario -eq 'UpdateFresh' -and !($copying | Where-Object { $_ -lt 50 }))) {
            throw "No live progress during ${Scenario}: $($meter -join ',')"
        }
        if ($Scenario -eq 'Update') {
            & "$PSScriptRoot/Test-UpgradeGuardLog.ps1" -Log $log
            Write-Host "PASS animated passive update without buttons or input on $env:ARCH ($($meter -join ','))"
        } else {
            Write-Host "PASS first install from a portable client on $env:ARCH ($($meter -join ','))"
        }
        return
    }
    $passive=$Scenario -in 'PassiveBusy','PassiveRetired'
    if ($passive -or $Scenario -in 'OwnerCancel','OwnerRetry','SameOwnerCancel') {
        $exe=Join-Path $env:NOTFS_QA 'FixtureEditor.exe'
        $ready=Join-Path $env:NOTFS_QA "$Scenario.ready"
        $compiler="$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
        & $compiler /nologo /target:winexe "/out:$exe" /reference:System.Windows.Forms.dll (Join-Path $PSScriptRoot 'FixtureEditor.cs')
        if ($LASTEXITCODE) { throw 'Test editor build failed' }
        $hiddenOwner=$passive -or $Scenario -eq 'SameOwnerCancel'
        $style=if ($hiddenOwner) { 'Hidden' } else { 'Normal' }
        $arguments="`"$ready`""
        if ($Scenario -eq 'PassiveRetired') { $arguments+=' --retired' }
        elseif ($hiddenOwner) { $arguments+=' --hidden' }
        $editor=Start-Process $exe -ArgumentList $arguments -WindowStyle $style -PassThru
        $null=Wait-NoTFSControl {
            $editor.Refresh()
            if ($editor.HasExited) { throw 'Test editor failed to open the DLL' }
            if (!(Test-Path $ready)) {return $false}
            if ($hiddenOwner) {return $editor.MainWindowHandle -eq 0}
            $editor.MainWindowTitle -eq 'QA File Owner'
        } 'test editor locking the installed DLL' 15
        if ($passive) {
            # Use the exact switch set shipped in the 0.9.4 updater.
            $client=Start-Process msiexec.exe -PassThru -WindowStyle Hidden -ArgumentList "/i `"$Package`" /passive /norestart /l*v `"$log`""
            if (!$client.WaitForExit(90000) -or $client.ExitCode -ne 1603 -or $editor.HasExited -or
                !(Select-String -Quiet -SimpleMatch 'NoTFS guard: file in use' $log) -or
                (Select-String -Quiet -SimpleMatch 'Doing action: RemoveExistingProducts' $log)) {
                throw "Passive upgrade did not stop safely before removal. Exit $($client.ExitCode)"
            }
            Write-Host "PASS passive update kept the editor open and stopped before removing the old product ($Scenario)"
            return
        }
    }
    if ($Scenario -in 'InUse','BusyCancel','Open' -and (Get-Process TfsDesktop -ErrorAction SilentlyContinue)) {
        throw 'Unexpected NoTFS instance before UI launch'
    }
    if ($Scenario -in 'InUse','BusyCancel') {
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
    # Exercise the package policy for normal double-clicks, with no switch masking it.
    $restart=if ($Scenario -in 'Open','Repair') { '' } else { '/norestart' }
    $client=Start-Process msiexec.exe -PassThru -ArgumentList "/i `"$Package`" $restart $options `"$log`""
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
        $announcer=[NoTFSFixture.LiveHeading]::new($wizard)
        Invoke-NoTFSButton $primary
        if ($Scenario -eq 'CopyCancel') {
            Wait-NoTFSFileCopy
            Invoke-NoTFSButton $secondary
            Confirm-NoTFSHeading 'Confirm'
            Invoke-NoTFSButton (Get-NoTFSControl 'Secondary' 'Stop')
        }
        if ($Scenario -in 'InUse','BusyCancel') {
            Confirm-NoTFSHeading 'InUse'
            $names=Get-NoTFSControl 'Owners' ''
            if ($names.Current.Name -notmatch 'NoTFS' -or (Get-NoTFSControl 'Detail' '').Current.Name -notin $labels.Tray) {
                throw 'No tray exit guidance for the installed application'
            }
            if ($Scenario -eq 'BusyCancel') {
                Invoke-NoTFSButton (Get-NoTFSControl 'Secondary' 'Cancel')
            } else {
                Stop-NoTFSFixture
                Invoke-NoTFSButton (Get-NoTFSControl 'Primary' 'Retry')
            }
        }
        if ($editor) {
            Confirm-NoTFSHeading 'InUse'
            $names=(Get-NoTFSControl 'Owners' '').Current.Name
            if ($editor.HasExited -or $names -notmatch 'NoTFS Test Editor|FixtureEditor|QA File Owner' -or
                (Get-NoTFSControl 'Detail' '').Current.Name -notin $labels.Other) {
                throw 'Expected a live external file owner and a retry instruction'
            }
            if ($Scenario -like '*Cancel') {
                Invoke-NoTFSButton (Get-NoTFSControl 'Secondary' 'Cancel')
            } else {
                if (!$editor.CloseMainWindow() -or !$editor.WaitForExit(7000)) { throw 'Cannot release test lock' }
                Invoke-NoTFSButton (Get-NoTFSControl 'Primary' 'Retry')
            }
        }
        $final=switch -Wildcard ($Scenario) { '*Cancel' {'Canceled'} 'Newer' {'Newer'} 'Repair' {'Repaired'} default {'Done'} }
        Confirm-NoTFSHeading $final
        $announcer.Dispose()
        $announcer=$null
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
    if ($editor -and $Scenario -like '*Cancel' -and $editor.HasExited) { throw 'MSI closed the unrelated editor' }
    if (!$restart) {
        foreach ($property in 'REBOOT = ReallySuppress','MSIRESTARTMANAGERCONTROL = DisableShutdown','REINSTALLMODE = amus') {
            if (!(Select-String -Quiet -SimpleMatch "Property(S): $property" -LiteralPath $log)) {
                throw "Missing $property at the MSI engine"
            }
        }
        Write-Host "PASS $Scenario suppresses automatic restarts and shutdown without /norestart"
    }
    if ($Scenario -eq 'BusyCancel') {
        if ($holder.HasExited -or (Select-String -Quiet -SimpleMatch 'Doing action: InstallInitialize' -LiteralPath $log)) {
            throw 'The busy upgrade touched the client or entered the transaction'
        }
        Stop-NoTFSFixture
    }
    if ($Scenario -eq 'Open') {
        $app=Wait-NoTFSApp
        if (!$app.CloseMainWindow() -or !$app.WaitForExit(20000) -or $app.ExitCode) { throw 'Failed to close launched client' }
    }
    if ($meter.Count) { Write-Host "Visible MSI progress $Scenario on $env:ARCH $($meter -join ',')" }
    Write-Host "PASS full MSI $Scenario ($expected) on $env:ARCH"
} catch {
    if ($wizard) {
        foreach ($id in 'Heading','ActionText','Percent','Primary','Secondary','Detail','Owners') {
            try { Write-Host "$id $((Find-NoTFSItem $wizard $id).Current.Name)" } catch {}
        }
    }
    if (Test-Path -LiteralPath $log) {
        Select-String -Path $log -Pattern 'EmbeddedUI|NoTFS setup UI|SFXCA|Return value 3|Error [0-9]{4}|InstallInitialize|RemoveExistingProducts|FilesInUse|NoTFSCheckOwners|NoTFS guard|Action (start|ended).*InstallFiles|MainEngineThread' |
            Select-Object -Last 35 | ForEach-Object { Write-Host $_.Line }
    }
    throw
} finally {
    if ($editor -and !$editor.HasExited) {
        Set-Content -LiteralPath "$ready.done" 'close'
        if (!$editor.WaitForExit(7000)) { throw 'Cannot close test editor' }
    }
    if ($announcer) { $announcer.Dispose() }
    if ($settings) { $settings.DeleteValue('Background',$false); $settings.Dispose() }
}
