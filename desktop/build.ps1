# Run from a checkout. Only local build output is produced.
param([ValidateSet("x64","arm64")][string]$Arch="x64", [string]$OutputPath)
$Arch=$Arch.ToLowerInvariant()
$platform=if ($Arch -eq 'arm64') { 'ARM64' } else { 'x64' }
$rustTarget=if ($Arch -eq 'arm64') { 'aarch64-pc-windows-msvc' } else { 'x86_64-pc-windows-msvc' }
$suffix=if ($Arch -eq 'arm64') { '-arm64' } else { '' }
$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
try {
    # Verify the pinned package, signature and individual extracted files.
    # The helper downloads only when the package is absent.
    & (Join-Path $PWD.Path 'tools/prepare-tdlib.ps1') -Arch $Arch
    $argsRust=@()
    $rustOutput='target/release'
    if ($Arch -eq 'arm64' -or $env:PROCESSOR_ARCHITECTURE -eq 'ARM64') {
        $argsRust=@('--target',$rustTarget)
        $rustOutput="target/$rustTarget/release"
    }
    cargo build --locked --release -p tfs --target-dir target @argsRust
    if ($LASTEXITCODE -ne 0) { throw 'TFS build failed.' }

    $project = Join-Path $PSScriptRoot 'TfsDesktop.csproj'
    $output = if ($OutputPath) { [IO.Path]::GetFullPath($OutputPath) } else { Join-Path $PSScriptRoot "out$suffix" }
    dotnet restore $project -p:Platform=$platform --locked-mode --source https://api.nuget.org/v3/index.json
    if ($LASTEXITCODE -ne 0) { throw 'NuGet restore failed.' }

    dotnet publish $project -p:Platform=$platform -c Release --no-restore -p:DebugType=None -o $output
    if ($LASTEXITCODE -ne 0) { throw 'WinUI publish failed. Close any running desktop app and retry.' }

    $native = Join-Path $output 'tdlib'
    [void][IO.Directory]::CreateDirectory($native)
    if ([IO.File]::GetAttributes($native) -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Unexpected redirect in the TDLib output path.'
    }
    $files = @('tdjson.dll', 'libz.dll', "libcrypto-3-$Arch.dll", "libssl-3-$Arch.dll", 'LICENSE.txt')
    foreach ($entry in Get-ChildItem -LiteralPath $native -Force) {
        if ($entry.Name -notin $files -or $entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Unexpected file in TDLib output: $($entry.Name)"
        }
    }
    foreach ($name in $files) {
        $src = Join-Path "target/tdlib$suffix" $name
        $dest = Join-Path $native $name
        Copy-Item -LiteralPath $src -Destination $dest -Force
        if ((Get-FileHash -LiteralPath $src).Hash -ne (Get-FileHash -LiteralPath $dest).Hash) {
            throw "Native file mismatch: $name"
        }
    }

    $cli = Join-Path $output 'tfs.exe'
    $gui = Join-Path $output 'TfsDesktop.exe'
    if (!(Test-Path -LiteralPath $gui -PathType Leaf) -or
        (Get-FileHash -LiteralPath $cli).Hash -ne (Get-FileHash -LiteralPath "$rustOutput/tfs.exe").Hash) {
        throw 'Missing executable or CLI copy does not match the Rust build.'
    }
    $machine = if ($Arch -eq 'arm64') { 0xAA64 } else { 0x8664 }
    foreach ($path in @($gui,$cli,(Join-Path $native 'tdjson.dll'))) {
        $bytes = [IO.File]::ReadAllBytes($path)
        if ([BitConverter]::ToUInt16($bytes,[BitConverter]::ToInt32($bytes,60)+4) -ne $machine) {
            throw "Wrong architecture: $path"
        }
    }
    if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString() -ne $Arch) {
        Write-Output "Cross-built: $gui. Run --smoke-test on $Arch."
        return
    }
    $startup = Start-Process -FilePath $gui -ArgumentList '--smoke-test' -PassThru -WindowStyle Hidden
    # Use the same startup budget as the installed and portable Windows checks.
    if (!$startup.WaitForExit(30000) -or $startup.ExitCode -ne 0) {
        # The packaging work directory is temporary on Actions. Keep the
        # failing control and the synthetic smoke-test stack in the job log.
        Get-Content -LiteralPath "$output\startup-test.log" -Tail 30 -ErrorAction Continue |
            Where-Object { $_ -notlike 'Built-in labels *' } | Write-Host
        throw "WinUI startup failed. See $output\startup-test.log"
    }
    dotnet run --project (Join-Path $PSScriptRoot 'tests/AdapterSmoke.csproj') -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Offline drive adapter test failed.' }
    Write-Output "Ready: $gui"
}
finally {
    Pop-Location
}
