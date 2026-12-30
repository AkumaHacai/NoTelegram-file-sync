#Requires -Version 7.2
$ErrorActionPreference='Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true' -or $env:ARCH -notin 'x64','arm64') {
    throw 'Only use disposable Windows runners'
}
Set-Location candidate
$arch=$env:ARCH
$install="$env:LOCALAPPDATA\Programs\NoTFS"
if (Test-Path $install) { throw 'Expected a clean runner' }
$env:NOTFS_QA=(New-Item -ItemType Directory -Path "$env:RUNNER_TEMP/fixture-$([guid]::NewGuid().ToString('N'))").FullName
dotnet tool install wix --version 4.0.6 --tool-path target/wix
if ($LASTEXITCODE) {throw 'Cannot acquire WiX'}
dotnet build tools/setup/Setup.csproj -c Release -p:Platform=$arch -p:RestoreLockedMode=true
if ($LASTEXITCODE) {throw 'UI build failed'}
$ui=(Get-Item "tools/setup/bin/$arch/Release/net48/Setup.CA.dll").FullName
dotnet build tools/setup-guard/UpgradeGuard.csproj -c Release -p:Platform=$arch -p:RestoreLockedMode=true
if ($LASTEXITCODE) {throw 'Guard build failed'}
$guard=(Get-Item "tools/setup-guard/bin/$arch/Release/net48/UpgradeGuard.CA.dll").FullName
# A private upgrade code keeps these two fixture MSIs unrelated to any real release.
$xml=@"
<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">
  <Package Name="NoTFS" Manufacturer="NoTFS" Version="0.9.501"
           Scope="perUser" UpgradeCode="DBD56F2C-0EA3-4066-95EA-637468F98217" InstallerVersion="500">
    <UI><EmbeddedUI SourceFile="$ui" IgnoreInfo="yes" /></UI>
    <Property Id="NoTFSVersion" Value="fixture" />
    <Property Id="NoTFSArch" Value="$arch" />
    <Property Id="REBOOT" Value="ReallySuppress" />
    <Property Id="MSIRESTARTMANAGERCONTROL" Value="DisableShutdown" />
    <Property Id="REINSTALLMODE" Value="amus" />
    <Binary Id="UpgradeGuard" SourceFile="$guard" />
    <CustomAction Id="NoTFSCheckOwners" BinaryRef="UpgradeGuard" DllEntry="NoTFSCheckOwners" Execute="immediate" Return="check" />
    <InstallExecuteSequence>
      <Custom Action="NoTFSCheckOwners" After="InstallValidate" Condition="WIX_UPGRADE_DETECTED AND NOT Installed" />
    </InstallExecuteSequence>
    <MajorUpgrade Schedule="afterInstallInitialize" AllowSameVersionUpgrades="yes"
                  DowngradeErrorMessage="A newer version of NoTFS is already installed." />
    <MediaTemplate EmbedCab="yes" />
    <StandardDirectory Id="LocalAppDataFolder"><Directory Id="Programs" Name="Programs"><Directory Id="INSTALLFOLDER" Name="NoTFS">
      <Component Id="Fixture" Guid="0F14A6ED-A21F-4BA2-AC82-1B42778E399B">
        <RegistryValue Root="HKCU" Key="Software\NoTFS-QA\Installer" Name="Test" Type="string" Value="[ProductVersion]" KeyPath="yes" />
        <RemoveFolder Id="RF" On="uninstall" />
        <File Id="F1" Source="tools/setup/bin/$arch/Release/net48/Setup.dll" Name="TfsDesktop.dll" />
        <File Id="F2" Source="THIRD_PARTY_NOTICES.md" />
      </Component>
    </Directory></Directory></StandardDirectory>
    <Feature Id="Application"><ComponentRef Id="Fixture" /></Feature>
  </Package>
</Wix>
"@
foreach ($v in 'old','new') {
    # Same product version and same DLL version, but the prior MSI lacks both safety defaults.
    $source=if ($v -eq 'old') {
        $xml -replace '(?m)^\s*<Property Id="(MSIRESTARTMANAGERCONTROL|REINSTALLMODE)" [^>]+/>','' -replace '(?s)<Binary .+?</InstallExecuteSequence>',''
    } else { $xml }
    Set-Content "$v.wxs" $source -Encoding utf8NoBOM
    ./target/wix/wix.exe build "$v.wxs" -arch $arch -o "$v.msi"
    if ($LASTEXITCODE) {throw 'Cannot create sample'}
}
function Invoke-TestMSI([string]$action,[string]$version) {
    $item=(Get-Item "$version.msi").FullName
    $p=Start-Process msiexec.exe -WindowStyle Hidden -PassThru -ArgumentList "/$action `"$item`" /qn /norestart"
    if (!$p.WaitForExit(60000) -or $p.ExitCode){throw "Unexpected exit $($p.ExitCode) from /$action"}
}
$package=(Get-Item new.msi).FullName
./tools/setup-tests/Test-MsiWindow.ps1 -Package $package -Scenario Install
$hash=(Get-FileHash "$install/TfsDesktop.dll").Hash
$fp=[IO.File]::Open("$install/TfsDesktop.dll",'Append','Write','None')
try { $fp.WriteByte(42) } finally { $fp.Dispose() }
Remove-Item -LiteralPath "$install/THIRD_PARTY_NOTICES.md"
./tools/setup-tests/Test-MsiWindow.ps1 -Package $package -Scenario Repair
if (!(Test-Path "$install/THIRD_PARTY_NOTICES.md") -or (Get-FileHash "$install/TfsDesktop.dll").Hash -ne $hash) {throw 'Incomplete repair'}
Invoke-TestMSI x new
Invoke-TestMSI i old
./tools/setup-tests/Test-MsiWindow.ps1 -Package $package -Scenario SameOwnerCancel
if ((Get-FileHash "$install/TfsDesktop.dll").Hash -ne $hash) {throw 'Cancellation changed the original file'}
./tools/setup-tests/Test-MsiWindow.ps1 -Package $package -Scenario OwnerCancel
./tools/setup-tests/Test-MsiWindow.ps1 -Package $package -Scenario OwnerRetry
# Verify default no-reboot handling even when the owner cannot be released.
# Keep the original open handle in an independent hidden test process.
& ./tools/test-msi-tables.ps1 -Path $package -Version '0.9.501'
$guard="$env:NOTFS_QA/HiddenEditor.exe"
$env:QA_HIDDEN='1'
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe "/out:$guard" /reference:System.Windows.Forms.dll (Join-Path $PSScriptRoot 'FixtureEditor.cs')
if ($LASTEXITCODE) {throw 'Cannot build test owner'}
function Test-LockedInstaller([string]$name,[string]$flags) {
    $ready="$env:NOTFS_QA/$name.ready"
    $owner=Start-Process $guard -ArgumentList "`"$ready`"" -WindowStyle Hidden -PassThru
    try {
        $clock=[Diagnostics.Stopwatch]::StartNew()
        while (!(Test-Path $ready)) {
            if ($owner.HasExited -or $clock.Elapsed.TotalSeconds -gt 12) { throw 'Could not open installed file' }
            Start-Sleep -Milliseconds 80
        }
        $p=Start-Process msiexec.exe -PassThru -WindowStyle Hidden -ArgumentList "/i `"$package`" $flags /l*v $name.log"
        if (!$p.WaitForExit(70000)) {throw "Stalled: $name"}
        $held=$owner.HasExited
        $pending=Select-String -Quiet -LiteralPath "$name.log" -Pattern 'ScheduleReboot|Must reboot|Scheduling reboot|Scheduling .* at (reboot|restart)|ReplacedInUseFiles|PendingFileRename|Scheduling file .* replaced|Scheduling file .*overwrite'
        $suppressed=Select-String -Quiet -SimpleMatch 'Property(S): REBOOT = ReallySuppress' "$name.log"
        Write-Host "$name code=$($p.ExitCode) ownerExited=$held suppressed=$suppressed pending=$([bool]$pending)"
        Get-Content "$name.log" | Where-Object {$_ -match 'MainEngineThread is returning|RESTART MANAGER.*shut|^Property\(S\): (REBOOT |ReplacedInUseFiles|REINSTALLMODE|MSIRESTARTMANAGERCONTROL)|File in Use:|Scheduling reboot|Doing action: RemoveExistingProducts'} | Select-Object -Last 20
        if ($name -like 'PASSIVE_*') {
            Get-Content "$name.log" | Where-Object {$_ -match 'NoTFS guard|SFXCA|NoTFSCheckOwners|Exception|Return value 3'} | Select-Object -Last 18
            if ($held -or !$suppressed -or $p.ExitCode -ne 1603 -or $pending -or
                !(Select-String -Quiet -SimpleMatch 'NoTFS guard: file in use' "$name.log") -or
                (Select-String -Quiet -SimpleMatch 'Doing action: RemoveExistingProducts' "$name.log")) {
                throw 'Expected to stop safely without starting removal'
            }
            return
        }
        if (!$suppressed -or $held -or $p.ExitCode -notin 0,3010) {throw "Unexpected shutdown or exit in $name"}
        if ($name -eq 'QUIET_REPAIR' -and ($p.ExitCode -ne 3010 -or !$pending)) {throw 'Expected delayed replacement'}
    } finally {
        Set-Content -LiteralPath "$ready.done" 'close'
        if (!$owner.WaitForExit(6000)) {throw 'Test editor did not release its file'}
    }
}
Test-LockedInstaller QUIET_REPAIR '/qn REINSTALL=ALL'
Invoke-TestMSI x new
Invoke-TestMSI i old
Test-LockedInstaller PASSIVE_UPGRADE '/passive /norestart'
if ((Get-FileHash "$install/TfsDesktop.dll").Hash -ne $hash) {throw 'Passive update changed the original file'}
$retry=Start-Process msiexec.exe -PassThru -WindowStyle Hidden -ArgumentList "/i `"$package`" /passive /norestart /l*v retry.log"
if (!$retry.WaitForExit(70000) -or $retry.ExitCode) {throw 'Passive update failed after release'}
Invoke-TestMSI x new
if (Test-Path "$install/TfsDesktop.dll") {throw 'Unexpected files after removing the upgraded product'}
Write-Host "PASS passive retry after lock on $arch"
Write-Host "PASS fixture install, repair, owner cancel and retry, uninstall on $arch"

# Ask the real cost engine for more space than available. No volume is
# formatted or filled. The only possible file writes are the two fixture files.
$free=([IO.DriveInfo]::new([IO.Path]::GetPathRoot($install))).AvailableFreeSpace
$units=[int][Math]::Ceiling($free / 1GB)+6
if ($units -gt 1500) {throw 'Unexpected test disk size'}
$cost=(1..$units|ForEach-Object {'<ReserveCost Id="R'+$_+'" Directory="INSTALLFOLDER" RunLocal="1073741824" RunFromSource="0" />'}) -join [Environment]::NewLine
$xml.Replace('<File Id="F1"', $cost+'<File Id="F1"') | Set-Content shortage.wxs -Encoding utf8NoBOM
./target/wix/wix.exe build shortage.wxs -arch $arch -o shortage.msi
if ($LASTEXITCODE) {throw 'Cannot build the ReserveCost fixture'}
$short=(Get-Item shortage.msi).FullName
Add-Type -Namespace TestSetup -Name Confirm -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern System.IntPtr GetDlgItem(System.IntPtr dlg,int id);
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool PostMessageW(System.IntPtr window,uint msg,System.IntPtr w,System.IntPtr l);
'@
$app=Start-Process msiexec.exe -PassThru -WindowStyle Hidden -ArgumentList "/i `"$short`" /norestart /l*v! shortage.log"
$root=[Windows.Automation.AutomationElement]::RootElement
function Find-UIItem($scope,$id) {
    $scope.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new(
      [Windows.Automation.AutomationElement]::AutomationIdProperty,$id))
}
function Click-UIItem($item){$item.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()}
$clock=[Diagnostics.Stopwatch]::StartNew()
$started=$false
$heading=''
$seen=@{}
while (!$app.HasExited -and $clock.Elapsed.TotalSeconds -lt 50) {
    Start-Sleep -Milliseconds 180
    try {
        $wizard=$root.FindFirst([Windows.Automation.TreeScope]::Children,[Windows.Automation.PropertyCondition]::new(
          [Windows.Automation.AutomationElement]::AutomationIdProperty,'NoTFSSetup'))
        if (!$wizard) {continue}
        if ((Get-Process -Id $wizard.Current.ProcessId).Name -ne 'msiexec') {throw 'Not a wizard'}
        $status=(Find-UIItem $wizard 'Heading').Current.Name
        $label=(Find-UIItem $wizard 'Secondary').Current.Name
        $state="HOST state=[$status] actions=[$label]"
        if (!$seen[$state]) {Write-Host $state; $seen[$state]=$true}
        if (!$started) {
            $primary=Find-UIItem $wizard 'Primary'
            if (!$primary -or $primary.Current.Name -ne 'Install') {continue}
            Click-UIItem $primary
            $started=$true
            continue
        }
        $dialogs=$root.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::ClassNameProperty,'#32770'))
        foreach($dlg in $dialogs) {
            if ($dlg.Current.ProcessId -ne $wizard.Current.ProcessId) {continue}
            $controls=$dlg.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.Condition]::TrueCondition)
            $summary=($controls|ForEach-Object {"$($_.Current.AutomationId)=$($_.Current.Name)"}) -join ','
            if (!$seen[$summary]){Write-Host "HOST modal $summary";$seen[$summary]=$true}
            # Only cancel this fixture. Windows asks for one more confirmation.
            if ($summary.Contains('Out of disk space')) { $id='2';$expected='Cancel' }
            elseif ($summary.Contains('Are you sure you want to cancel?')) { $id='6';$expected='Yes' }
            else {throw 'Unexpected prompt for the test package'}
            if ($id) {
                $button=Find-UIItem $dlg $id
                if (!$button -or !$button.Current.IsEnabled -or $button.Current.Name -cne $expected) {continue}
                Write-Host "DISK dialog $($button.Current.Name) class=$($button.Current.ClassName)"
                $pattern=$null
                if ($button.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern,[ref]$pattern)) {
                    $pattern.Invoke()
                } else {
                    # Classic Windows Installer buttons may lack UIA Invoke.
                    $child=[TestSetup.Confirm]::GetDlgItem($dlg.Current.NativeWindowHandle,[int]$id)
                    if (!$child -or $child.ToInt64() -ne $button.Current.NativeWindowHandle -or $button.Current.ClassName -ne 'Button' -or
                        ![TestSetup.Confirm]::PostMessageW($child,0xf5,0,0)) {throw 'Could not address the test message button'}
                }
                break
            }
        }
        $second=Find-UIItem $wizard 'Secondary'
        if ($second.Current.Name -eq 'Close' -and $second.Current.IsEnabled) {
            $heading=(Find-UIItem $wizard 'Heading').Current.Name
            Click-UIItem $second
            break
        }
    } catch [Windows.Automation.ElementNotAvailableException] { }
}
$null=$app.WaitForExit(3000)
Get-Content shortage.log -Tail 10|Where-Object {$_ -match 'MSI|Action'} |ForEach-Object {Write-Host $_.Substring(0,[Math]::Min(180,$_.Length))}
Get-Content shortage.log | Where-Object {$_ -match '^Property\(S\): (OutOfDiskSpace|PrimaryVolumeSpace)|[Aa]ction ended.*(InstallValidate|InstallFiles)|[Ee]rror 1307|MainEngineThread is returning|[Nn]ot enough disk|[Ii]nsufficient disk'} | Select-Object -Last 12
$written=Test-Path "$install/TfsDesktop.dll"
Write-Host "DISK requestedGiB=$units free=$free code=$($app.ExitCode) heading=[$heading] wroteFiles=$written"
if ($written -or !$app.HasExited -or $app.ExitCode -ne 1602 -or $heading -cne 'Installation canceled' -or
    !(Select-String -LiteralPath 'shortage.log' -Pattern 'Out of disk space|OutOfDiskSpace.+1|error 1307|[Nn]ot enough.*space|[Ii]nsufficient disk' -Quiet)) {throw 'Unexpected disk shortage result'}
Write-Host "PASS real Windows Installer cost rejection on $arch"

# Architecture changes can retire a native DLL present only in the old MSI.
# Force that situation without requiring an emulated client or closing Explorer.
$xml.Replace('Name="TfsDesktop.dll"','Name="TfsReplacement.dll"') | Set-Content replaced.wxs -Encoding utf8NoBOM
./target/wix/wix.exe build replaced.wxs -arch $arch -o replaced.msi
if ($LASTEXITCODE) {throw 'Cannot build changed payload'}
$package=(Get-Item replaced.msi).FullName
Invoke-TestMSI i old
Test-LockedInstaller PASSIVE_RETIRED '/passive /norestart'
if ((Test-Path "$install/TfsReplacement.dll") -or (Get-FileHash "$install/TfsDesktop.dll").Hash -ne $hash) {throw 'Retired file was lost'}
Invoke-TestMSI i replaced
if ((Test-Path "$install/TfsDesktop.dll") -or (Get-FileHash "$install/TfsReplacement.dll").Hash -ne $hash) {throw 'Replacement after release failed'}
Invoke-TestMSI x replaced
Write-Host "PASS owner of a retired DLL and successful retry on $arch"
