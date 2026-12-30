#Requires -Version 7.2
param(
    [Parameter(Mandatory)][ValidateSet('x64','arm64')][string]$Arch,
    [Parameter(Mandatory)][string]$Crt,
    [string]$Wix = 'wix',
    [string]$Destination = (Join-Path $PSScriptRoot '../target/dist'),
    [string]$StableFixture,
    [string]$SameVersionFixture
)
$ErrorActionPreference='Stop'
$Arch=$Arch.ToLowerInvariant()
$repo=Split-Path -Parent $PSScriptRoot
$project=([xml](Get-Content "$repo/desktop/TfsDesktop.csproj" -Raw)).Project.PropertyGroup
$version=$project.Version
. "$PSScriptRoot/msi-version.ps1"
$msiVersion=Get-NoTFSMsiVersion $version $project.VersionSuffix
$name="NoTFS-$version-win-$Arch"
$work=New-Item -ItemType Directory -Path "$repo/target/$name-$([guid]::NewGuid())"
$stage="$work/app"
$dist=New-Item -ItemType Directory -Force -Path $Destination
$flags=$env:CARGO_ENCODED_RUSTFLAGS
try {
    $remap="--remap-path-prefix=$env:USERPROFILE=/build"
    $env:CARGO_ENCODED_RUSTFLAGS=if ($flags) { "$flags$([char]31)$remap" } else { $remap }
    & "$repo/desktop/build.ps1" -Arch $Arch -OutputPath $stage
} finally { $env:CARGO_ENCODED_RUSTFLAGS=$flags }
if (Test-Path "$stage/startup-test.log") { Remove-Item -LiteralPath "$stage/startup-test.log" }
Copy-Item -LiteralPath "$repo/LICENSE" -Destination $stage
& "$repo/tools/package-notices.ps1" -Arch $Arch -Stage $stage
if ((Split-Path -Leaf (Split-Path -Parent (Resolve-Path $Crt))) -ne $Arch) { throw 'Wrong CRT architecture directory' }
foreach ($dll in 'msvcp140','msvcp140_1','msvcp140_2','msvcp140_atomic_wait','msvcp140_codecvt_ids','vcruntime140','vcruntime140_1','concrt140') {
    $source=Join-Path $Crt "$dll.dll"
    $sig=Get-AuthenticodeSignature -LiteralPath $source
    if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation,') { throw "Unverified CRT: $source" }
    Copy-Item -LiteralPath $source -Destination $stage
}

$uiProject="$PSScriptRoot/setup/Setup.csproj"
dotnet build $uiProject -c Release -p:Platform=$Arch -p:RestoreLockedMode=true
if ($LASTEXITCODE) { throw 'Embedded setup UI build failed' }
$uiFile="$PSScriptRoot/setup/bin/$Arch/Release/net48/Setup.CA.dll"
$ui=[Security.SecurityElement]::Escape($uiFile)
# DTF cannot export an embedded UI and a custom action from the same assembly.
dotnet build "$PSScriptRoot/setup-guard/UpgradeGuard.csproj" -c Release -p:Platform=$Arch -p:RestoreLockedMode=true
if ($LASTEXITCODE) { throw 'Upgrade guard build failed' }
$guardFile="$PSScriptRoot/setup-guard/bin/$Arch/Release/net48/UpgradeGuard.CA.dll"
$guard=[Security.SecurityElement]::Escape($guardFile)
$icon=[Security.SecurityElement]::Escape("$repo/brand/NoTFS.ico")
$displayVersion=if ($project.VersionSuffix) { "$version-$($project.VersionSuffix)" } else { $version }

# One component per directory, with a stable HKCU key path for per-user installs.
function Write-TfsDirectory([string]$dir) {
    $relative=[IO.Path]::GetRelativePath($stage,$dir)
    $guid=[guid]::new([byte[]][Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes("NoTFS/$relative"))[0..15])
    $id='D'+$guid.ToString('N')
    if ($dir -eq $stage) { $id='INSTALLFOLDER' }
    $leaf=[Security.SecurityElement]::Escape((Split-Path -Leaf $dir))
    if ($dir -eq $stage) { $leaf='NoTFS' }
    "<Directory Id='$id' Name='$leaf'>"
    foreach ($sub in Get-ChildItem -LiteralPath $dir -Directory) { Write-TfsDirectory $sub.FullName }
    "<Component Id='C$id' Guid='$guid'>"
    "<RegistryValue Root='HKCU' Key='Software\NoTFS\Installer' Name='$id' Type='string' Value='[ProductVersion]' KeyPath='yes' />"
    "<RemoveFolder Id='R$id' On='uninstall' />"
    foreach ($file in Get-ChildItem -LiteralPath $dir -File) {
        $script:count++
        $source=[Security.SecurityElement]::Escape($file.FullName)
        "<File Id='F$count' Source='$source' />"
    }
    '</Component></Directory>'
    $refs.Add("<ComponentRef Id='C$id' />")
}

$script:count=0
$refs=[Collections.Generic.List[string]]::new()
$directories=Write-TfsDirectory $stage
$xml=@"
<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">
  <Package Name="NoTFS" Manufacturer="NoTFS" Version="$msiVersion"
           Scope="perUser" UpgradeCode="65A320AF-50EC-49CA-9F52-E6EE7E07BC91" InstallerVersion="500">
    <UI>
      <EmbeddedUI SourceFile="$ui" SupportBasicUI="yes" IgnoreInfo="yes" />
    </UI>
    <Icon Id="NoTFS.ico" SourceFile="$icon" />
    <Property Id="ARPPRODUCTICON" Value="NoTFS.ico" />
    <Property Id="NoTFSVersion" Value="$displayVersion" />
    <Property Id="NoTFSArch" Value="$Arch" />
    <Property Id="REBOOT" Value="ReallySuppress" />
    <Property Id="MSIRESTARTMANAGERCONTROL" Value="DisableShutdown" />
    <!-- A repair must replace damaged files even when their version survived.
         During an upgrade, check all files for locks before the old MSI removes them. -->
    <Property Id="REINSTALLMODE" Value="amus" />
    <Binary Id="UpgradeGuard" SourceFile="$guard" />
    <CustomAction Id="NoTFSCheckOwners" BinaryRef="UpgradeGuard" DllEntry="NoTFSCheckOwners" Execute="immediate" Return="check" />
    <InstallExecuteSequence>
      <Custom Action="NoTFSCheckOwners" After="InstallValidate" Condition="WIX_UPGRADE_DETECTED AND NOT Installed" />
    </InstallExecuteSequence>
    <!-- Remove the old product inside the rollback transaction, before copying files. -->
    <MajorUpgrade Schedule="afterInstallInitialize" AllowSameVersionUpgrades="yes"
                  DowngradeErrorMessage="A newer version of NoTFS is already installed." />
    <MediaTemplate EmbedCab="yes" />
    <StandardDirectory Id="LocalAppDataFolder">
      <Directory Id="Programs" Name="Programs">$directories</Directory>
    </StandardDirectory>
    <StandardDirectory Id="ProgramMenuFolder">
      <Component Id="StartMenu" Guid="*">
        <Shortcut Id="Launch" Name="NoTFS" Target="[INSTALLFOLDER]TfsDesktop.exe" WorkingDirectory="INSTALLFOLDER" />
        <RegistryValue Root="HKCU" Key="Software\NoTFS\Installer" Name="StartMenu" Type="integer" Value="1" KeyPath="yes" />
      </Component>
    </StandardDirectory>
    <Feature Id="Application"><ComponentRef Id="StartMenu" />$refs</Feature>
  </Package>
</Wix>
"@
$xml | Set-Content "$work/app.wxs" -Encoding utf8NoBOM
& $Wix build "$work/app.wxs" -arch $Arch -o "$work/$name.msi"
if ($LASTEXITCODE) { throw 'Installer build failed' }
& "$PSScriptRoot/test-msi-tables.ps1" -Path "$work/$name.msi" -Version $msiVersion
& $Wix msi decompile "$work/$name.msi" -x "$work/check" -o "$work/check.wxs"
if ($LASTEXITCODE) { throw 'Cannot extract installer' }
$package=([xml](Get-Content -Raw -LiteralPath "$work/check.wxs")).Wix.Package
if ($package.Name -ne 'NoTFS' -or $package.Version -ne $msiVersion -or
    !$package.SelectSingleNode(".//*[local-name()='Shortcut' and @Name='NoTFS']")) {
    throw 'Unexpected installer name, version or Start menu shortcut'
}
$embedded="$work/check/MsiEmbeddedUI/Setup.CA.dll"
if (!$package.UI.EmbeddedUI -or (Get-FileHash $embedded).Hash -ne (Get-FileHash $uiFile).Hash) {
    throw 'Missing or mismatched embedded setup UI'
}
# The managed UI is AnyCPU, but Windows Installer loads a native DTF host.
$pe=[IO.File]::ReadAllBytes($embedded)
$machine=[BitConverter]::ToUInt16($pe, [BitConverter]::ToInt32($pe,60) + 4)
if ($machine -ne @{x64=0x8664; arm64=0xAA64}[$Arch]) { throw "Wrong setup UI architecture for $Arch" }
$guardBinary="$work/check/Binary/UpgradeGuard"
if ((Get-FileHash $guardBinary).Hash -ne (Get-FileHash $guardFile).Hash) { throw 'Missing or mismatched upgrade guard' }
$pe=[IO.File]::ReadAllBytes($guardBinary)
if ([BitConverter]::ToUInt16($pe, [BitConverter]::ToInt32($pe,60) + 4) -ne $machine) { throw 'Wrong upgrade guard architecture' }
foreach ($entry in ([xml]$xml).SelectNodes("//*[local-name()='File']")) {
    if ((Get-FileHash -LiteralPath $entry.Source).Hash -ne (Get-FileHash -LiteralPath "$work/check/File/$($entry.Id)").Hash) {
        throw "Installer payload mismatch: $($entry.Id)"
    }
}
# A second build with a different ProductCode, changed text and a retired DLL.
# Keep test fixtures out of the release directory.
if ($SameVersionFixture) {
    $old=New-Item -ItemType Directory -Path "$work/previous"
    $notice='THIRD_PARTY_NOTICES.md'
    Copy-Item -LiteralPath "$stage/$notice" -Destination $old
    Add-Content -LiteralPath "$old/$notice" -Value 'Same-version test fixture'
    $source=[Security.SecurityElement]::Escape((Get-Item "$stage/$notice").FullName)
    $prior=[Security.SecurityElement]::Escape((Get-Item "$old/$notice").FullName)
    $dll=[Security.SecurityElement]::Escape((Get-Item "$stage/TfsDesktop.dll").FullName)
    $fixture=$xml.Replace("Source='$source' />","Source='$prior' /><File Id='Retired' Name='Previous.dll' Source='$dll' />")
    if ($fixture -ceq $xml) { throw 'No alternate payload for the same-version fixture' }
    $fixture | Set-Content "$work/previous.wxs" -Encoding utf8NoBOM
    & $Wix build "$work/previous.wxs" -arch $Arch -o $SameVersionFixture
    if ($LASTEXITCODE) { throw 'Same-version MSI fixture build failed' }
}
# Use the candidate payload to test the transition to the final MSI version.
# The fixture stays outside the distributable package directory.
if ($StableFixture -and $project.VersionSuffix) {
    $stableVersion=Get-NoTFSMsiVersion $version ''
    $xml.Replace('Version="'+$msiVersion+'"','Version="'+$stableVersion+'"') |
        Set-Content "$work/stable.wxs" -Encoding utf8NoBOM
    & $Wix build "$work/stable.wxs" -arch $Arch -o $StableFixture
    if ($LASTEXITCODE) { throw 'MSI upgrade fixture build failed' }
}
[IO.Compression.ZipFile]::CreateFromDirectory($stage,"$work/$name.zip")
Copy-Item -LiteralPath "$work/$name.msi","$work/$name.zip" -Destination $dist -Force
Get-ChildItem -LiteralPath $dist -File | Where-Object Name -in @("NoTFS-$version-win-x64.msi","NoTFS-$version-win-x64.zip","NoTFS-$version-win-arm64.msi","NoTFS-$version-win-arm64.zip") |
    Sort-Object Name | ForEach-Object { "$((Get-FileHash $_.FullName).Hash)  $($_.Name)" } |
    Set-Content "$dist/SHA256SUMS.txt" -Encoding ascii
Write-Output "Packaged $count files from $stage"
