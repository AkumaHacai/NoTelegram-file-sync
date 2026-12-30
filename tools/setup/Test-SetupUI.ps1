#Requires -Version 5.1
# Run in Windows PowerShell (STA, .NET Framework) after building Setup.csproj.
# Render the real WPF controls off screen. Never open an MSI or change the Windows theme.
param(
    [ValidateSet('x64','arm64')][string]$Arch='x64',
    [string]$Screenshots,
    [ValidateSet(96,144,192)][int]$Dpi=96
)
$ErrorActionPreference='Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop' -or [Threading.Thread]::CurrentThread.ApartmentState -ne 'STA') {
    throw 'Use powershell.exe -NoProfile -STA -File tools/setup/Test-SetupUI.ps1'
}
Add-Type -AssemblyName PresentationFramework,PresentationCore,WindowsBase
$assembly=[Reflection.Assembly]::LoadFrom("$PSScriptRoot/bin/$Arch/Release/net48/Setup.dll")
$type=$assembly.GetType('NoTFS.Setup.SetupWindow', $true)
$flags=[Reflection.BindingFlags]'Instance,NonPublic'
if ($Screenshots) { $Screenshots=(New-Item $Screenshots -ItemType Directory -Force).FullName }

function Test-Layout([string]$state) {
    $root=$window.Content
    $width=$window.Width
    $height=$window.Height
    $root.Measure([Windows.Size]::new($width,$height))
    $root.Arrange([Windows.Rect]::new(0,0,$width,$height))
    $root.UpdateLayout()
    if ($root.DesiredSize.Width -gt $width -or $root.DesiredSize.Height -gt $height) { throw "Overflow: $language $state" }
    $heading=$window.FindName('Heading')
    $primary=$window.FindName('Primary')
    $secondary=$window.FindName('Secondary')
    $status=$window.FindName('Status')
    if (!$primary.Content -or !$secondary.Content -or ($state -ne 'start' -and !$heading.Text)) {
        throw "Missing text: $language $state"
    }
    if ($state -eq 'start' -and $status.Visibility -ne 'Collapsed') { throw 'Unexpected status' }
    if ($state -ne 'start' -and $status.Visibility -ne 'Visible') { throw 'Missing status' }
    $working=$state -in 'progress','update'
    if (($window.FindName('FolderArt').Visibility -eq 'Visible') -ne $working -or
        ($working -and $window.FindName('StatusIcon').Visibility -ne 'Collapsed')) { throw 'Incorrect progress art' }
    if ($state -eq 'update') {
        foreach ($id in 'Welcome','CloseButton','Actions','Primary') {
            if ($window.FindName($id).Visibility -ne 'Collapsed') { throw "Visible in update: $id" }
        }
        if ($window.FindName('Bar').Value -ne 64 -or $window.FindName('Percent').Text -ne '64 %' -or
            $window.FindName('Meter').Visibility -ne 'Visible' -or !$window.FindName('ActionText').Text -or
            $heading.ActualHeight -gt 38 -or $status.ActualHeight -gt ($height-36)) { throw "Update layout: $language" }
    }
    if ($state -eq 'progress') {
        if ($window.FindName('Bar').Value -ne 64 -or $window.FindName('Percent').Text -ne '64 %' -or
            $primary.Visibility -ne 'Collapsed' -or $secondary.ActualWidth -ne 222) { throw 'Progress layout' }
    }
    if ($state -in 'busy','confirm') {
        if ($primary.Visibility -ne 'Visible' -or $secondary.Visibility -ne 'Visible' -or
            ($window.FindName('Owners').Visibility -eq 'Visible') -ne ($state -eq 'busy') -or
            $window.FindName('Meter').Visibility -ne 'Collapsed') { throw 'Invalid installer question' }
    }
    if ($state -in 'done','failed','canceled','newer') {
        if ($window.FindName('Meter').Visibility -ne 'Collapsed' -or
            ($primary.Visibility -eq 'Visible') -ne ($state -eq 'done') -or
            ($window.FindName('Check').Visibility -eq 'Visible') -ne ($state -eq 'done') -or
            ($window.FindName('Problem').Visibility -eq 'Visible') -ne ($state -eq 'failed') -or
            $window.FindName('Detail').Text) { throw 'Invalid final controls' }
    }
    if ($state -ne 'start' -and ($heading.DesiredSize.Width -ge $width -or
        $status.ActualHeight -gt 258)) { throw "Status clipped: $language $state" }
    if (!$primary.FocusVisualStyle -or !$secondary.FocusVisualStyle) { throw 'Missing keyboard focus outline' }
    if ($theme -eq 'contrast' -and $primary.Background -ne [Windows.SystemColors]::HighlightBrush) {
        throw 'High contrast must use system colors'
    }
    if (!$Screenshots) { return }
    $bitmap=[Windows.Media.Imaging.RenderTargetBitmap]::new([math]::Ceiling($width*$Dpi/96),[math]::Ceiling($height*$Dpi/96),$Dpi,$Dpi,[Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($root)
    $encoder=[Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $stream=[IO.File]::Create("$Screenshots/$language-$theme-$state.png")
    try { $encoder.Save($stream) } finally { $stream.Dispose() }
}

$project=([xml](Get-Content "$PSScriptRoot/../../desktop/TfsDesktop.csproj" -Raw)).Project.PropertyGroup
$version=$project.Version
if ($project.VersionSuffix) { $version += "-$($project.VersionSuffix)" }
$previous=[Threading.Thread]::CurrentThread.CurrentUICulture
try {
    foreach ($language in 'ru','en','zh-Hans','fa') {
        [Threading.Thread]::CurrentThread.CurrentUICulture=[Globalization.CultureInfo]::GetCultureInfo($language)
        foreach ($theme in 'light','dark','contrast') {
            $window=$type.GetConstructors($flags)[0].Invoke(@($version,$Arch,$false,$false,[Action]{}))
            try {
                $type.GetMethod('ApplyPalette',$flags).Invoke($window,@(($theme -eq 'dark'),($theme -eq 'contrast')))
                Test-Layout start
                $type.GetMethod('PrimaryClick',$flags).Invoke($window,@($null,$null))
                $type.GetMethod('UpdateProgress',$flags).Invoke($window,@(64,'Copy'))
                Test-Layout progress
                $answer=$type.GetMethod('AskRetry',$flags).Invoke($window,@(,[string[]]@('NoTFS')))
                Test-Layout busy
                $type.GetMethod('PrimaryClick',$flags).Invoke($window,@($null,$null))
                if (!$answer.IsCompleted -or !$answer.Result) { throw 'Busy retry did not resume' }
                $window.Close()
                Test-Layout confirm
                $window.Close()
                Test-Layout progress
                foreach ($outcome in 'failed','newer','canceled','done') {
                    $type.GetMethod('Complete',$flags).Invoke($window,@(($outcome -eq 'done'),($outcome -eq 'canceled'),($outcome -eq 'newer')))
                    Test-Layout $outcome
                }
            } finally { $window.Close() }
            $window=$type.GetConstructors($flags)[0].Invoke(@($version,$Arch,$false,$true,[Action]{}))
            try {
                $type.GetMethod('ApplyPalette',$flags).Invoke($window,@(($theme -eq 'dark'),($theme -eq 'contrast')))
                $type.GetMethod('UpdateProgress',$flags).Invoke($window,@(64,'Copy'))
                Test-Layout update
            } finally { $type.GetMethod('Complete',$flags).Invoke($window,@($true,$false,$false)) }
        }
    }
} finally { [Threading.Thread]::CurrentThread.CurrentUICulture=$previous }
'PASS 4 languages, 3 palettes, 9 setup states including updates'

$bin=Split-Path $assembly.Location
$dtf=[Reflection.Assembly]::LoadFrom("$bin/WixToolset.Dtf.WindowsInstaller.dll")
Add-Type -Path "$PSScriptRoot/../setup-tests/SetupMessages.cs" -ReferencedAssemblies @(
    $assembly.Location, $dtf.Location, 'WindowsBase', 'PresentationCore', 'PresentationFramework', 'System.Xaml')
[SetupMessages]::Run($Arch)
'PASS automatic update starts once, animates, honors reduced motion and closes without prompts'
'PASS progress stays monotonic across upgrade, first install and final MSI reset'
'PASS DTF progress resets, product identity, file owners, cancel, busy STA and shutdown'
'PASS InstallEnd after cancel request shows the actual failure, cancellation or success'
