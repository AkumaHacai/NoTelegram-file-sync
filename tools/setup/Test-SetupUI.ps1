#Requires -Version 5.1
# Run in Windows PowerShell (STA, .NET Framework) after building Setup.csproj.
# Render the real WPF controls off screen. Never open an MSI or change the Windows theme.
param(
    [ValidateSet('x64','arm64')][string]$Arch='x64',
    [string]$Screenshots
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
    $root.Measure([Windows.Size]::new(508,369))
    $root.Arrange([Windows.Rect]::new(0,0,508,369))
    $root.UpdateLayout()
    if ($root.DesiredSize.Width -gt 508 -or $root.DesiredSize.Height -gt 369) { throw "Overflow: $language $state" }
    $heading=$window.FindName('Heading')
    $primary=$window.FindName('Primary')
    $secondary=$window.FindName('Secondary')
    $status=$window.FindName('Status')
    if (!$primary.Content -or !$secondary.Content -or ($state -ne 'start' -and !$heading.Text)) {
        throw "Missing text: $language $state"
    }
    if ($state -eq 'start' -and $status.Visibility -ne 'Collapsed') { throw 'Unexpected status' }
    if ($state -ne 'start' -and $status.Visibility -ne 'Visible') { throw 'Missing status' }
    if ($state -eq 'progress') {
        if ($window.FindName('Bar').Value -ne 64 -or $window.FindName('Percent').Text -ne '64 %' -or
            $primary.Visibility -ne 'Collapsed' -or $secondary.ActualWidth -ne 222) { throw 'Progress layout' }
    }
    if ($state -in 'done','failed','canceled') {
        if ($window.FindName('Meter').Visibility -ne 'Collapsed' -or
            ($primary.Visibility -eq 'Visible') -ne ($state -eq 'done') -or
            ($window.FindName('Check').Visibility -eq 'Visible') -ne ($state -eq 'done')) { throw 'Invalid final controls' }
    }
    if (!$Screenshots) { return }
    $bitmap=[Windows.Media.Imaging.RenderTargetBitmap]::new(508,369,96,96,[Windows.Media.PixelFormats]::Pbgra32)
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
        foreach ($theme in 'light','dark') {
            $window=$type.GetConstructors($flags)[0].Invoke(@($version,$Arch,$false,[Action]{}))
            try {
                $type.GetMethod('ApplyPalette',$flags).Invoke($window,@(($theme -eq 'dark')))
                Test-Layout start
                $type.GetMethod('PrimaryClick',$flags).Invoke($window,@($null,$null))
                $type.GetMethod('UpdateProgress',$flags).Invoke($window,@(64,'Copy'))
                Test-Layout progress
                foreach ($outcome in 'failed','canceled','done') {
                    $type.GetMethod('Complete',$flags).Invoke($window,@(($outcome -eq 'done'),($outcome -eq 'canceled')))
                    Test-Layout $outcome
                }
            } finally { $window.Close() }
        }
    }
} finally { [Threading.Thread]::CurrentThread.CurrentUICulture=$previous }
'PASS 4 languages, 2 palettes, 5 setup states'
