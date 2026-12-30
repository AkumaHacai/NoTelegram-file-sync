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
    $source=if ($v -eq 'old') { $xml.Replace('0.9.501','0.9.499') } else { $xml }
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
./tools/setup-tests/Test-MsiWindow.ps1 -Package $package -Scenario OwnerCancel
./tools/setup-tests/Test-MsiWindow.ps1 -Package $package -Scenario OwnerRetry
Invoke-TestMSI x new
Write-Host "PASS fixture install, repair, owner cancel and retry, uninstall on $arch"
