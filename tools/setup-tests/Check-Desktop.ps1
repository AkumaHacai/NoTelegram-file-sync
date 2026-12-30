#Requires -Version 7.2
using namespace System.Windows.Automation
param([Parameter(Mandatory)][string]$Package)
$ErrorActionPreference='Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true' -or $env:ARCH -notin 'x64','arm64') {
    throw 'Only use disposable Windows runners'
}
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Drawing
Add-Type -Path "$PSScriptRoot/HostedDesktop.cs"
$root=[AutomationElement]::RootElement
$installed="$env:LOCALAPPDATA\Programs\NoTFS\TfsDesktop.exe"
if ((Test-Path $installed) -or (Test-Path "$env:LOCALAPPDATA\TFS-Desktop") -or
    (Get-Process TfsDesktop -ErrorAction SilentlyContinue)) {throw 'Expected empty installation and profile'}
function Close-TestSignIn {
    if ($env:ARCH -ne 'arm64') {return}
    # Old hosted images may still have the first sign-in surface above Explorer.
    $session=(Get-Process -Id $PID).SessionId
    foreach ($process in Get-Process -Name WWAHost -ErrorAction SilentlyContinue) {
        if ($process.SessionId -ne $session -or $process.Path -ne "$env:SystemRoot\System32\WWAHost.exe") {continue}
        $family=[Text.StringBuilder]::new(128)
        $len=[uint32]$family.Capacity
        if ([TestDesktop.Shell]::GetPackageFamilyName($process.Handle,[ref]$len,$family) -eq 0 -and
            $family.ToString() -ceq 'Microsoft.Windows.CloudExperienceHost_cw5n1h2txyewy') {
            Write-Host 'Closing the identified first sign-in surface on the test VM'
            [void]$process.CloseMainWindow()
            if (!$process.WaitForExit(3000)) { $process.Kill(); $null=$process.WaitForExit(5000) }
            Start-Sleep -Seconds 5
        }
    }
}
Close-TestSignIn
$proof=New-Item -ItemType Directory -Force -Path proof
function Close-TestStart {
    # A new Windows 11 account may still be showing the initial Start menu.
    # Only dismiss that shell surface on our hosted test desktop.
    $front=[TestDesktop.Shell]::GetForegroundWindow()
    $active=[uint32]0
    $null=[TestDesktop.Shell]::GetWindowThreadProcessId($front,[ref]$active)
    if ($active) {Write-Host "Foreground process=$((Get-Process -Id $active -ErrorAction SilentlyContinue).Name)"}
    foreach ($start in Get-Process -Name StartMenuExperienceHost,SearchHost -ErrorAction SilentlyContinue) {
        $family=[Text.StringBuilder]::new(128)
        $len=[uint32]$family.Capacity
        if ($start.SessionId -ne (Get-Process -Id $PID).SessionId -or
            [TestDesktop.Shell]::GetPackageFamilyName($start.Handle,[ref]$len,$family) -ne 0) {continue}
        Write-Host "Shell process=$($start.Name) family=$family main=$($start.MainWindowHandle)"
        if ($family.ToString() -notin 'Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy',
            'MicrosoftWindows.Client.CBS_cw5n1h2txyewy','MicrosoftWindows.Client.Core_cw5n1h2txyewy') {continue}
        if ($active -eq $start.Id -and [TestDesktop.Shell]::GetForegroundWindow() -eq $front) {
            [TestDesktop.Shell]::keybd_event(27,0,0,0)
            [TestDesktop.Shell]::keybd_event(27,0,2,0)
            Start-Sleep -Milliseconds 800
        }
        $start.Refresh()
        if ($start.MainWindowHandle -ne 0 -and [TestDesktop.Shell]::IsWindowVisible($start.MainWindowHandle)) {
            Write-Host 'Hiding first Start menu on hosted Windows'
            [void][TestDesktop.Shell]::ShowWindowAsync($start.MainWindowHandle,0)
            Start-Sleep -Milliseconds 500
        }
    }
}
function Wait-For([scriptblock]$test,[string]$label,[int]$seconds=40) {
    $clock=[Diagnostics.Stopwatch]::StartNew()
    do {
        try {
            $result=& $test
            if ($result) { return $result }
        } catch [ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 120
    } while ($clock.Elapsed.TotalSeconds -lt $seconds)
    throw "Timeout waiting for $label"
}
function Get-Child($scope,[string]$id,[TreeScope]$tree=[TreeScope]::Descendants) {
    $scope.FindFirst($tree,[PropertyCondition]::new([AutomationElement]::AutomationIdProperty,$id))
}
function Click-Control($window,$id) {
    $button=Wait-For { $b=Get-Child $window $id;if($b -and $b.Current.IsEnabled -and !$b.Current.IsOffscreen){$b} } $id
    Write-Host "Invoke $id $($button.Current.Name)"
    $button.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
}
function Save-Window($window,[string]$label,[int]$owner) {
    Start-Sleep -Milliseconds 550
    $bounds=$window.Current.BoundingRectangle
    Write-Host "Capture $label $bounds"
    if ($window.Current.ProcessId -ne $owner -or $bounds.IsEmpty -or $bounds.Width -gt 950 -or $bounds.Height -gt 820) {
        throw 'Unexpected window or bounds'
    }
    $center=[Windows.Point]::new([int]($bounds.Left+$bounds.Width/2),[int]($bounds.Top+$bounds.Height/2))
    $hit=[AutomationElement]::FromPoint($center)
    if (!$hit -or $hit.Current.ProcessId -ne $owner){ Write-Host "Window $label not available for a capture";return }
    $picture=[Drawing.Bitmap]::new([int]$bounds.Width,[int]$bounds.Height)
    $graphics=[Drawing.Graphics]::FromImage($picture)
    try {
        $graphics.CopyFromScreen([int]$bounds.X,[int]$bounds.Y,0,0,$picture.Size)
        $picture.Save("$proof/$label.png",[Drawing.Imaging.ImageFormat]::Png)
        Write-Host "Screenshot $label $($picture.Size)"
    } finally { $graphics.Dispose(); $picture.Dispose() }
}
function Find-TrayMenu {
    foreach ($window in $root.FindAll([TreeScope]::Children,[PropertyCondition]::new([AutomationElement]::ProcessIdProperty,$app.Id))) {
        $button=Get-Child $window 'TrayQuit'
        if ($button -and !$button.Current.IsOffscreen) {return $window}
    }
}
function Get-TrayOwner {
    $bar=[TestDesktop.Shell]::FindWindowW('Shell_TrayWnd',0)
    if (!$bar) {return}
    $taskbarOwner=[uint32]0
    if (![TestDesktop.Shell]::GetWindowThreadProcessId($bar,[ref]$taskbarOwner)) {return}
    $proc=Get-Process -Id $taskbarOwner -ErrorAction SilentlyContinue
    if ($proc.Name -eq 'explorer' -and $proc.SessionId -eq (Get-Process -Id $PID).SessionId) {return $proc.Id}
}
function Click-Tray {
    $bar=[TestDesktop.Shell]::FindWindowW('Shell_TrayWnd',0)
    if (!$bar) {return $false}
    $shell=[AutomationElement]::FromHandle($bar).Current.ProcessId
    if ((Get-Process -Id $shell).Name -ne 'explorer'){throw 'Not Explorer'}
    $log=@{}
    for ($i=0; $i -lt 12; ++$i) {
        $rect=[TestDesktop.Shell+Rect]::new()
        $hr=[TestDesktop.Shell]::Locate($handle,[ref]$rect)
        $state="Rect hr=$hr left=$($rect.Left) top=$($rect.Top) right=$($rect.Right) bottom=$($rect.Bottom)"
        if (!$log[$state]) {Write-Host $state; $log[$state]=$true}
        $toggle=$null
        foreach ($kind in 'Shell_TrayWnd','NotifyIconOverflowWindow','TopLevelWindowForOverflowXamlIsland') {
            $hwnd=[TestDesktop.Shell]::FindWindowW($kind,0)
            if (!$hwnd -or ![TestDesktop.Shell]::IsWindowVisible($hwnd)){continue}
            $area=[AutomationElement]::FromHandle($hwnd)
            if ($area.Current.ProcessId -ne $shell) { continue }
            $items=$area.FindAll([TreeScope]::Descendants,[Condition]::TrueCondition)
            foreach($item in $items) {
                try {
                    if ($item.Current.ProcessId -ne $shell) {continue}
                    $name=$item.Current.Name
                    $bounds=$item.Current.BoundingRectangle
                    $class=$item.Current.ClassName
                    if ($kind -eq 'Shell_TrayWnd' -and $name -match '^(Show hidden icons|Notification ?Chevron)$') {$toggle=$item}
                    if ($name -notmatch 'NoTFS' -or $class -like '*TaskListButton*') {continue}
                    $state="Found NoTFS in $kind, class=$class offscreen=$($item.Current.IsOffscreen) rect=$bounds"
                    if (!$log[$state]) {Write-Host $state; $log[$state]=$true}
                    if ($bounds.IsEmpty -or $bounds.Width -lt 2 -or $bounds.Width -gt 96 -or $bounds.Height -gt 96) {continue}
                    $point=[Windows.Point]::new([int]($bounds.Left+$bounds.Width/2),[int]($bounds.Top+$bounds.Height/2))
                    if (![TestDesktop.Shell]::SetCursorPos($point.X,$point.Y)) {continue}
                    $match=[AutomationElement]::FromPoint($point)
                    for ($j=0; $match -and $j -lt 5; $j++){
                        if($match.Current.ProcessId -ne $shell) { break }
                        # On some builds the hit test ends at the XAML host. In that case
                        # require both the named overflow item AND the exact shell HWND/ID rect.
                        $exact=$hr -eq 0 -and $kind -ne 'Shell_TrayWnd' -and !$item.Current.IsOffscreen -and
                            $match.Current.NativeWindowHandle -eq $hwnd.ToInt64() -and
                            $rect.Left -eq $bounds.Left -and $rect.Top -eq $bounds.Top -and
                            $rect.Right -eq $bounds.Right -and $rect.Bottom -eq $bounds.Bottom
                        if([Automation]::Compare($item,$match) -or $exact){
                            Write-Host "Confirmed click target; exact overflow HWND, ID and bounds=$exact"
                            [TestDesktop.Shell]::mouse_event(8,0,0,0,0)
                            [TestDesktop.Shell]::mouse_event(16,0,0,0,0)
                            Write-Host "Right-click via Explorer on NoTFS ($kind)"
                            return $true
                        }
                        $match=[TreeWalker]::ControlViewWalker.GetParent($match)
                    }
                } catch [ElementNotAvailableException] { }
            }
        }
        if ($hr -eq 0 -and $rect.Right -gt $rect.Left -and $rect.Bottom -gt $rect.Top) {
            $pt=[Windows.Point]::new([int](($rect.Right+$rect.Left)/2),[int](($rect.Top+$rect.Bottom)/2))
            if ([TestDesktop.Shell]::SetCursorPos($pt.X,$pt.Y)) {
                $hit=[AutomationElement]::FromPoint($pt)
                if($hit -and $hit.Current.ProcessId -eq $shell){
                    $found=$hit.Current.Name -match 'NoTFS'
                    $state="Explorer hit class=$($hit.Current.ClassName), matches=$found"
                    if (!$log[$state]) {Write-Host $state; $log[$state]=$true}
                    if($found -and $hit.Current.ClassName -notlike '*TaskListButton*'){
                        [TestDesktop.Shell]::mouse_event(8,0,0,0,0)
                        [TestDesktop.Shell]::mouse_event(16,0,0,0,0)
                        Write-Host 'Right-click via Shell_NotifyIconGetRect and verified UIA target'
                        return $true
                    }
                }
            }
        }
        if($toggle -and $i -in 0,7) {
            $action=$null
            if($toggle.TryGetCurrentPattern([InvokePattern]::Pattern,[ref]$action)) { $action.Invoke() }
            elseif($toggle.TryGetCurrentPattern([TogglePattern]::Pattern,[ref]$action) -and $action.Current.ToggleState -eq 'Off') { $action.Toggle() }
            Write-Host "Chevron native pattern=$($null -ne $action)"
        }
        Start-Sleep -Milliseconds 500
    }
    return $false
}
function Invoke-InstalledMSI([string]$action,[string]$path=$Package) {
    $job=Start-Process msiexec.exe -PassThru -WindowStyle Hidden -ArgumentList "/$action `"$path`" /qn /norestart"
    if (!$job.WaitForExit(90000) -or $job.ExitCode){throw "MSI /$action failed with $($job.ExitCode)"}
}
function Show-Wizard([string]$logPath) {
    $argsMSI="/i `"$Package`" /norestart"
    if ($logPath) {
        $argsMSI+=" /l*v `"$logPath`""
    }
    $script:client=Start-Process msiexec.exe -PassThru -WindowStyle Hidden -ArgumentList $argsMSI
    $win=Wait-For {Get-Child $root 'NoTFSSetup' ([TreeScope]::Children)} 'embedded installer'
    if ((Get-Process -Id $win.Current.ProcessId).Name -ne 'msiexec') {throw 'Unexpected window'}
    [void][TestDesktop.Shell]::SetForegroundWindow([IntPtr]$win.Current.NativeWindowHandle)
    return $win
}
function Confirm-WizardExit {
    if (!$client.WaitForExit(15000) -or $client.ExitCode -ne 1602) {throw 'Expected canceled wizard'}
}
function Test-PreviewUpgrade {
    Invoke-InstalledMSI i (Get-Item preview/*.msi).FullName
    $dll=Join-Path (Split-Path $installed) 'TfsDesktop.dll'
    $old=[Diagnostics.FileVersionInfo]::GetVersionInfo($dll).ProductVersion
    if ($old -ne '0.9.5-pre.1+ae620112d07deac13ecfb8de81d694130fdb094b') {throw 'Wrong preview'}
    $env:QA_HIDDEN='1'
    $exe="$env:RUNNER_TEMP\PreviewTestEditor.exe"
    $signal="$env:RUNNER_TEMP\preview.ready"
    & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe "/out:$exe" /reference:System.Windows.Forms.dll (Join-Path $PSScriptRoot 'FixtureEditor.cs')
    if ($LASTEXITCODE) {throw 'Cannot build an unrelated editor'}
    $editor=Start-Process $exe -ArgumentList "`"$signal`"" -PassThru -WindowStyle Hidden
    $trace="$env:RUNNER_TEMP\preview-upgrade.log"
    try {
        $null=Wait-For { if($editor.HasExited){throw 'No test lock'};Test-Path $signal } 'hidden owner'
        $editor.Refresh()
        if ($editor.HasExited -or $editor.MainWindowHandle -ne 0) {throw 'No hidden editor'}
        try {
            $exclusive=[IO.File]::Open($dll,'Open','ReadWrite','None')
            $exclusive.Dispose()
            throw 'Test lock was not held'
        } catch [IO.IOException] {Write-Host 'PASS hidden editor holds the existing DLL'}
        $wizard=Show-Wizard $trace
        Click-Control $wizard 'Primary'
        $states=@{}
        $null=Wait-For {
            $heading=(Get-Child $wizard 'Heading').Current.Name
            $state="Dialog [$heading], appExited=$($editor.HasExited), action=$((Get-Child $wizard 'ActionText').Current.Name)"
            if (!$states[$state]) {Write-Host $state; $states[$state]=$true}
            if ($heading -in 'NoTFS is installed','NoTFS repaired','Installation canceled','Could not install NoTFS' -or
                $client.HasExited) {throw "Unexpected result instead of a lock notification: $state"}
            $heading -eq 'Files in use'
        } 'in-use warning from MSI' 45
        if ($editor.HasExited -or (Get-Child $wizard 'Owners').Current.Name -notmatch 'NoTFS Test Editor|PreviewTestEditor|QA File Owner') {
            throw 'Windows closed or failed to identify the hidden editor'
        }
        Save-Window $wizard 'external' $wizard.Current.ProcessId
        Write-Host "PASS identified hidden third-party file owner before upgrading $old"
    } catch {
        if (!$client.HasExited) {
            Save-Window $wizard 'failure' $wizard.Current.ProcessId
            $close=Get-Child $wizard 'Secondary'
            if ($close.Current.Name -eq 'Close') {
                Click-Control $wizard 'Secondary'
                [void]$client.WaitForExit(30000)
            }
        }
        Write-Host "Owner exited=$($editor.HasExited); setup exited=$($client.HasExited); code=$($client.ExitCode)"
        if (Test-Path $dll) { Write-Host "Installed version $((Get-Item $dll).VersionInfo.ProductVersion)" }
        if (Test-Path $trace) {
            Get-Content -LiteralPath $trace | Where-Object {
                $_ -match 'RESTART MANAGER|Restart Manager|File: TfsDesktop.dll|TfsDesktop.dll;|FileCopy\(SourceName=[^,]*TfsDesktop.dll|RemoveExistingProducts|FilesInUse|REINSTALLMODE|ReplacedInUseFiles|MainEngineThread is returning|MSIRESTARTMANAGERCONTROL|Return value 3'
            } | ForEach-Object { Write-Host $_.Substring(0,[Math]::Min(390,$_.Length)) }
        }
        throw
    } finally {
        Set-Content -LiteralPath "$signal.done" 'close'
        if (!$editor.WaitForExit(7000)) {throw 'Cannot release file'}
    }
    Click-Control $wizard 'Primary'
    $null=Wait-For { (Get-Child $wizard 'Heading').Current.Name -eq 'NoTFS is installed' } 'upgrade from the published preview' 120
    Save-Window $wizard 'upgraded' $wizard.Current.ProcessId
    Click-Control $wizard 'Secondary'
    if (!$client.WaitForExit(45000) -or $client.ExitCode) {throw 'Upgrade failed'}
    $new=[Diagnostics.FileVersionInfo]::GetVersionInfo($dll).ProductVersion
    if ($new -cne "0.9.5+$env:CHECK_SHA") {throw "Installed version $new"}
    Write-Host "PASS published $old replaced by $new"

    # Check the real public preview against the final product, without a fixture.
    $before=(Get-FileHash -LiteralPath $dll).Hash
    $preview=(Get-Item preview/*.msi).FullName
    $log=Join-Path $env:RUNNER_TEMP 'preview-downgrade.log'
    $attempt=Start-Process msiexec.exe -PassThru -WindowStyle Hidden -ArgumentList "/i `"$preview`" /qn /norestart /l*v `"$log`""
    if (!$attempt.WaitForExit(90000) -or $attempt.ExitCode -ne 1603 -or
        !(Select-String -Quiet -SimpleMatch 'A newer version of NoTFS is already installed.' -LiteralPath $log) -or
        (Get-FileHash -LiteralPath $dll).Hash -cne $before) {
        throw 'Preview downgrade was not blocked cleanly'
    }
    Write-Host 'PASS 0.9.5-pre.1 downgrade refused with the stable client intact'
}
$contrast=$null
$settings=$null
$app=$null
try {
    $before=[TestDesktop.Contrast]::Enabled()
    Close-TestStart
    Write-Host "Previous test VM contrast=$before"
    $contrast=[TestDesktop.Contrast]::new()
    $null=Wait-For { [TestDesktop.Contrast]::Enabled() } 'system contrast' 10
    Start-Sleep -Seconds 2
    Close-TestStart
    Write-Host ('PASS Windows high contrast on, background={0:X6}, text={1:X6}' -f [TestDesktop.Contrast]::GetSysColor(5),[TestDesktop.Contrast]::GetSysColor(8))
    $wizard=Show-Wizard
    Save-Window $wizard 'welcome' $wizard.Current.ProcessId
    Click-Control $wizard 'Secondary'
    Confirm-WizardExit
    if ($env:CHECK_RUN) {Test-PreviewUpgrade} else {Invoke-InstalledMSI i}
    $settings=[Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Software\NoTFS')
    if ($null -ne $settings.GetValue('Background')) {throw 'Background already configured'}
    $settings.SetValue('Background',1,[Microsoft.Win32.RegistryValueKind]::DWord)
    $app=Start-Process $installed -WindowStyle Hidden -PassThru
    $handle=Wait-For { $app.Refresh();if($app.HasExited){throw 'Client failed'};if($app.MainWindowHandle -ne 0){$app.MainWindowHandle} } 'NoTFS window'
    if (!$app.CloseMainWindow()) {throw 'Cannot close to tray'}
    Start-Sleep -Milliseconds 900
    $app.Refresh()
    if ($app.HasExited -or $app.MainWindowHandle -ne 0){throw 'Client is not in tray'}
    $wizard=Show-Wizard
    Click-Control $wizard 'Primary'
    $null=Wait-For { (Get-Child $wizard 'Heading').Current.Name -eq 'Files in use' } 'in-use warning'
    Save-Window $wizard 'busy' $wizard.Current.ProcessId
    Click-Control $wizard 'Secondary'
    $null=Wait-For { (Get-Child $wizard 'Heading').Current.Name -eq 'Installation canceled' } 'cancellation'
    Save-Window $wizard 'cancel' $wizard.Current.ProcessId
    Click-Control $wizard 'Secondary'
    Confirm-WizardExit
    Close-TestStart
    $clicked=Click-Tray
    if ($env:CHECK_RUN -and !$clicked) {throw 'No actual pointer click on the installed client'}
    if (!$clicked) {
        Write-Host 'No mouse target exposed. Requesting the menu by callback for contrast only.'
        if (![TestDesktop.Shell]::PostMessageW($handle,0x805b,1,0x205)) {throw 'No tray callback'}
    }
    $menu=Wait-For {Find-TrayMenu} 'tray commands' 12
    foreach($id in 'TrayOpen','TrayPause','TrayQuit') {
        $el=Get-Child $menu $id
        if (!$el.Current.Name -or !$el.Current.IsEnabled -or $el.Current.IsOffscreen) {throw "Missing $id"}
    }
    Save-Window $menu 'tray' $app.Id
    Click-Control $menu 'TrayOpen'
    $null=Wait-For { $app.Refresh(); $app.MainWindowHandle -eq $handle } 'main window returned'
    if (!$app.CloseMainWindow()) {throw 'Cannot hide after opening'}
    Start-Sleep -Seconds 1
    $app.Refresh()
    if ($app.HasExited -or $app.MainWindowHandle -ne 0) {throw 'Did not hide again'}
    Write-Host "PASS menu opened the original owner, closed to tray"
    $oldShell=Wait-For { Get-TrayOwner } 'original Explorer taskbar'
    & ./probe.exe --refresh-hosted-shell
    $restarted=$LASTEXITCODE
    # The helper refuses if Explorer is not the sole registered target.
    # Preserve the distinction from a successful real restart.
    Write-Host "Explorer restart status=$restarted"
    if ($restarted -notin 0,2) {throw "Explorer probe failed with $restarted"}
    $newShell=Wait-For {
        $current=Get-TrayOwner
        if ($current -and ($restarted -ne 0 -or $current -ne $oldShell)) {return $current}
    } 'Explorer taskbar after restart' 35
    Write-Host "Explorer taskbar owner before=$oldShell after=$newShell changed=$($oldShell -ne $newShell)"
    Start-Sleep -Seconds 6
    # Explorer can reopen CloudExperienceHost on the first sign-in of this
    # Windows 11 VM. Check a stock icon independently before touching that
    # surface. Never send a TaskbarCreated message to the tested application.
    $icon=Join-Path (Split-Path -Parent $installed) 'Brand/NoTFS.ico'
    if (!(Test-Path $icon)) {throw 'Expected installed icon'}
    $shellReady=$false
    for ($attempt=0;$attempt -lt 6;$attempt++) {
        $rect=[TestDesktop.Shell+Rect]::new()
        $hr=[TestDesktop.Shell]::Locate($handle,[ref]$rect)
        & ./probe.exe $icon
        $probe=$LASTEXITCODE
        Write-Host "Probe after restart attempt=$attempt shell=$probe installed=$hr"
        if ($probe -eq 0) { $shellReady=$true;break }
        if ($probe -ne 3) {throw "Unexpected system tray error $probe"}
        Close-TestSignIn
        Start-Sleep -Seconds 2
    }
    if (!$shellReady) {throw 'The new taskbar did not accept even a Windows stock icon'}
    Close-TestStart
    $app.Refresh()
    if ($app.HasExited -or $app.MainWindowHandle -ne 0) {throw 'Explorer refresh lost the tray client'}
    $second=Click-Tray
    if (!$second) {throw 'Cannot click the tray icon after desktop refresh'}
    $menu=Wait-For {Find-TrayMenu} 'tray commands after restart' 15
    Write-Host "PASS icon still accessible with mouse after desktop refresh, restart=$restarted"
    Click-Control $menu 'TrayQuit'
    if (!$app.WaitForExit(18000) -or $app.ExitCode){throw 'Tray exit failed'}
    Write-Host "PASS accessible tray and exit under system high contrast, actual pointer=$clicked"
} finally {
    if ($settings){ $settings.DeleteValue('Background',$false);$settings.Dispose() }
    if ($contrast){ $contrast.Dispose(); Write-Host "Restored test VM high contrast=$([TestDesktop.Contrast]::Enabled())" }
    if ((Test-Path $installed) -and (!$app -or $app.HasExited) -and (!$client -or $client.HasExited)) { Invoke-InstalledMSI x }
}
exit 0
