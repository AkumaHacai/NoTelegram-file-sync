#Requires -Version 7.2
# Called after desktop/build.ps1. Only emit component names and license texts,
# never local build paths, package cache metadata or raw project.assets.json.
param(
    [Parameter(Mandatory)][ValidateSet('x64','arm64')][string]$Arch,
    [Parameter(Mandatory)][string]$Stage
)
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$arch=$Arch.ToLowerInvariant()
$target=if ($arch -eq 'arm64') {'aarch64-pc-windows-msvc'} else {'x86_64-pc-windows-msvc'}
$components=[ordered]@{}

function Add-NoTFSNotice([string]$Component, [string]$File) {
    $info=Get-Item -LiteralPath $File -ErrorAction Stop
    if (!$info.Length -or $info.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Invalid license file for $Component"
    }
    $digest=(Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash
    if (!$components.Contains($digest)) {
        $components[$digest]=@{Path=$info.FullName; Names=[Collections.Generic.List[string]]::new()}
    }
    $components[$digest].Names.Add("$Component / $($info.Name)")
}

function Add-NoTFSPackage([string]$Component, [string]$Directory) {
    $files=@(Get-ChildItem -LiteralPath $Directory -File | Where-Object {
        $_.Name -match '^(LICENSE|LICENCE|COPYRIGHT|COPYING|UNLICENSE|NOTICE|THIRD-PARTY-NOTICES)([-_.].*)?$'
    } | Sort-Object Name)
    if (!$files.Count) { throw "Review missing licenses for $Component" }
    foreach ($file in $files) { Add-NoTFSNotice $Component $file.FullName }
}

Add-NoTFSNotice 'TDLib 1.8.71' "$Stage/tdlib/LICENSE.txt"
Add-NoTFSNotice 'WiX Toolset DTF 4.0.6 (embedded MSI interface and upgrade check)' "$root/tools/setup/WiX-LICENSE.txt"
Add-NoTFSNotice 'OpenSSL 3.6.5 (Copyright 1998-2026 The OpenSSL Authors. All rights reserved.)' "$root/licenses/OpenSSL.txt"
Add-NoTFSNotice 'zlib 1.4' "$root/licenses/zlib.txt"

Push-Location -LiteralPath $root
try {
    $tree=cargo tree --locked -p tfs --target $target --edges normal,build --prefix none --format '{p}'
    if ($LASTEXITCODE) {throw 'Cannot determine packaged Rust dependencies'}
    $packages=cargo metadata --locked --format-version 1 --filter-platform $target | ConvertFrom-Json
    if ($LASTEXITCODE) {throw 'Cannot identify Rust license files'}
    $used=@{}
    foreach ($line in $tree) {
        if ($line -match '^(\S+) v(\S+)') { $used["$($Matches[1])/$($Matches[2])"]=$true }
    }
    foreach ($pkg in $packages.packages | Sort-Object name,version) {
        $id="$($pkg.name)/$($pkg.version)"
        if (!$used.ContainsKey($id)) {continue}
        $used.Remove($id)
        if ($pkg.source) {
            Add-NoTFSPackage "$id ($($pkg.license))" (Split-Path -Parent $pkg.manifest_path)
        }
    }
    if ($used.Count) {throw 'Unresolved dependency in Cargo license inventory'}
} finally { Pop-Location }

$assets=Get-Content -Raw -LiteralPath "$root/desktop/obj/project.assets.json" | ConvertFrom-Json -AsHashtable
$deps=Get-Content -Raw -LiteralPath "$Stage/TfsDesktop.deps.json" | ConvertFrom-Json -AsHashtable
$runtime=@($deps.libraries.Keys | Where-Object { $_ -like "runtimepack.Microsoft.NETCore.App.Runtime.win-$arch/*" })
if ($runtime.Count -ne 1) {throw 'Cannot locate packaged .NET runtime version'}
$ids=@($assets.libraries.Keys | Where-Object { $_ -match '^Microsoft\.(WindowsAppSDK\.|Web\.WebView2/)' })
$ids+=$runtime[0].Substring('runtimepack.'.Length)
foreach ($id in $ids | Sort-Object -Unique) {
    $dir=$assets.packageFolders.Keys | ForEach-Object {Join-Path $_ $id.ToLowerInvariant()} |
        Where-Object {Test-Path -LiteralPath $_ -PathType Container} | Select-Object -First 1
    if (!$dir) {throw "Missing NuGet package $id"}
    Add-NoTFSPackage $id $dir
}

$lines=foreach ($item in $components.Values) {
    '------------------------------------------------------------'
    $item.Names
    ''
    [IO.File]::ReadAllText($item.Path)
}
[IO.File]::WriteAllLines("$Stage/THIRD-PARTY-NOTICES.txt",[string[]]$lines,[Text.UTF8Encoding]::new($false))
Copy-Item -LiteralPath "$root/THIRD_PARTY_NOTICES.md" -Destination $Stage
Write-Output "Collected $($components.Count) distinct license and notice texts."
