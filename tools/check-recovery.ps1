#Requires -Version 7.2
# The same deterministic contents can be checked on another PC without the source.
[CmdletBinding(DefaultParameterSetName='Verify')]
param(
    [Parameter(Mandatory, ParameterSetName='Create')][switch]$CreateSample,
    [Parameter(Mandatory, ParameterSetName='Verify')][string]$Verify
)
$ErrorActionPreference='Stop'
$files=@{
    'note.txt' = [Text.Encoding]::UTF8.GetBytes("NoTFS sample`n")
    'nested/данные.bin' = [byte[]](0..255)
    'nested/zero.txt' = [byte[]]@()
}
if ($CreateSample) {
    $root=Join-Path ([IO.Path]::GetTempPath()) "NoTFS-sample-$([guid]::NewGuid())"
    [void](New-Item -ItemType Directory -Path $root)
    [void](New-Item -ItemType Directory -Path "$root/nested","$root/empty")
    foreach ($path in $files.Keys) {
        [IO.File]::WriteAllBytes((Join-Path $root $path),$files[$path])
    }
    Write-Output $root
    return
}

$root=Get-Item -LiteralPath $Verify -Force
if (!$root.PSIsContainer -or ($root.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Select the restored local folder containing note.txt.'
}
$entries=@(Get-ChildItem -LiteralPath $root.FullName -Recurse -Force)
if ($entries.Count -ne 5 -or ($entries | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint })) {
    throw 'Expected three files and two ordinary directories.'
}
foreach ($folder in 'empty','nested') {
    if (!(Test-Path -LiteralPath (Join-Path $root.FullName $folder) -PathType Container)) {
        throw "Missing directory $folder"
    }
}
foreach ($path in $files.Keys) {
    $file=Get-Item -LiteralPath (Join-Path $root.FullName $path) -Force
    $expected=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($files[$path]))
    if ($file.PSIsContainer -or $file.Length -ne $files[$path].Length -or
        (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -ne $expected) {
        throw "Contents differ for $path"
    }
}
Write-Output 'Passed. Three matching files, including a zero-byte file, and two directories, including an empty one.'
