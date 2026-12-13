#requires -Version 5.1
# Install only the pinned native libraries and license. Never load a package DLL here.
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$packageName = 'tdlib.native.win-x64.1.8.71.nupkg'
$uri = "https://api.nuget.org/v3-flatcontainer/tdlib.native.win-x64/1.8.71/$packageName"
$packageSha256 = '4135db43a402731a03316fcf3bec24859b6cd41a9a91ad077762e847f7ef1f9c'
$signer = '1F4B311D9ACC115C8DC8018B5A49E00FCE6DA8E2855F9F014CA6F34570BC482D'
$files = [ordered]@{
    'LICENSE.txt'         = 'c9bff75738922193e67fa726fa225535870d2aa1059f91452c411736284ad566'
    'libcrypto-3-x64.dll' = '4af95f1d619da2b541e8a4ad2a9536df7ecbb305d7c03d45757fa1994bdbe6cd'
    'libssl-3-x64.dll'    = '950c90e9989068fbf471c474dffb2ce0dd9e2b49c5adbd6218430910c04abe43'
    'libz.dll'            = '474a109ac4d001296e54b6a792d78f7b0aee11ec1b0cf5bed5411b15e6b4574b'
    'tdjson.dll'          = '468a07d3d597f602d9fadf8233d7b95058320a018672f19b4b61e863bd3c9879'
}

function Assert-TfsRegularPath([string] $Path) {
    if ([IO.File]::GetAttributes($Path) -band [IO.FileAttributes]::ReparsePoint) {
        throw "Refusing reparse point: $Path"
    }
}

function Assert-TfsDigest([string] $Path, [string] $Expected) {
    Assert-TfsRegularPath $Path
    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $Expected) {
        throw "SHA-256 mismatch: $Path"
    }
}

if ($env:OS -ne 'Windows_NT' -or -not [Environment]::Is64BitOperatingSystem) {
    throw 'This package is for Windows x64.'
}
$dotnet = (Get-Command dotnet.exe -CommandType Application).Source
$root = Split-Path -Parent $PSScriptRoot
$target = Join-Path $root 'target'
$output = Join-Path $target 'tdlib'
foreach ($dir in @($target, $output)) {
    [void][IO.Directory]::CreateDirectory($dir)
    Assert-TfsRegularPath $dir
}
foreach ($dll in (Get-ChildItem -LiteralPath $output -Filter '*.dll' -Force)) {
    if (-not $files.Contains($dll.Name)) { throw "Unexpected DLL in TDLib directory: $($dll.Name)" }
}

$work = Join-Path $output ('.verify-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($work)
$package = Join-Path $output $packageName
try {
    if (-not (Test-Path -LiteralPath $package)) {
        $download = Join-Path $work $packageName
        Invoke-WebRequest -UseBasicParsing -Uri $uri -OutFile $download -TimeoutSec 120
        Assert-TfsDigest $download $packageSha256
        [IO.File]::Move($download, $package)
    }
    Assert-TfsDigest $package $packageSha256

    # Keep SDK first-run state inside a private staging directory.
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $dotnet
    $start.WorkingDirectory = $work
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.Arguments = 'nuget verify --all --certificate-fingerprint ' + $signer + ' "' + $package + '"'
    foreach ($name in @('DOTNET_CLI_HOME', 'TEMP', 'TMP', 'NUGET_SCRATCH', 'NUGET_HTTP_CACHE_PATH')) {
        $start.EnvironmentVariables[$name] = $work
    }
    $start.EnvironmentVariables['DOTNET_GENERATE_ASPNET_CERTIFICATE'] = 'false'
    $start.EnvironmentVariables['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    $start.EnvironmentVariables['DOTNET_ADD_GLOBAL_TOOLS_TO_PATH'] = '0'
    $start.EnvironmentVariables['DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE'] = 'true'
    $start.EnvironmentVariables['DOTNET_NOLOGO'] = '1'
    $verify = [Diagnostics.Process]::Start($start)
    try {
        $verify.WaitForExit()
        if ($verify.ExitCode -ne 0) { throw 'NuGet signature verification failed.' }
    } finally { $verify.Dispose() }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($package)
    try {
        foreach ($name in $files.Keys) {
            $member = if ($name -eq 'LICENSE.txt') { $name } else { "runtimes/win-x64/native/$name" }
            $entry = $zip.GetEntry($member)
            if ($null -eq $entry) { throw "Missing $member" }
            $temp = Join-Path $work $name
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $temp)
            Assert-TfsDigest $temp $files[$name]
            $dest = Join-Path $output $name
            if (Test-Path -LiteralPath $dest) { Assert-TfsDigest $dest $files[$name] }
        }
    } finally { $zip.Dispose() }

    foreach ($name in $files.Keys) {
        $dest = Join-Path $output $name
        if (-not (Test-Path -LiteralPath $dest)) { [IO.File]::Move((Join-Path $work $name), $dest) }
        Assert-TfsDigest $dest $files[$name]
    }
    Write-Output "Verified TDLib 1.8.71 for Windows x64: $output"
} finally {
    # Remove only the new, uniquely named staging directory under this checkout.
    $resolved = (Resolve-Path -LiteralPath $work).Path
    Assert-TfsRegularPath $resolved
    if ((Split-Path -Parent $resolved) -eq $output -and (Split-Path -Leaf $resolved) -match '^\.verify-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
