# Run from a checkout. Only local build output is produced.
$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
try {
    # Verify the pinned package, signature and individual extracted files.
    # The helper downloads only when the package is absent.
    & (Join-Path $PWD.Path 'tools/prepare-tdlib.ps1')
    cargo build --locked --release -p tfs --target-dir target
    if ($LASTEXITCODE -ne 0) { throw 'TFS build failed.' }

    $project = Join-Path $PSScriptRoot 'TfsDesktop.csproj'
    $output = Join-Path $PSScriptRoot 'out'
    dotnet restore $project -p:Platform=x64 --locked-mode --source https://api.nuget.org/v3/index.json
    if ($LASTEXITCODE -ne 0) { throw 'NuGet restore failed.' }

    dotnet publish $project -p:Platform=x64 -c Release --no-restore -o $output
    if ($LASTEXITCODE -ne 0) { throw 'WinUI publish failed. Close any running desktop app and retry.' }

    $native = Join-Path $output 'tdlib'
    [void][IO.Directory]::CreateDirectory($native)
    if ([IO.File]::GetAttributes($native) -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Unexpected redirect in the TDLib output path.'
    }
    $files = @('tdjson.dll', 'libz.dll', 'libcrypto-3-x64.dll', 'libssl-3-x64.dll', 'LICENSE.txt')
    foreach ($entry in Get-ChildItem -LiteralPath $native -Force) {
        if ($entry.Name -notin $files -or $entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Unexpected file in TDLib output: $($entry.Name)"
        }
    }
    foreach ($name in $files) {
        $src = Join-Path 'target/tdlib' $name
        $dest = Join-Path $native $name
        Copy-Item -LiteralPath $src -Destination $dest -Force
        if ((Get-FileHash -LiteralPath $src).Hash -ne (Get-FileHash -LiteralPath $dest).Hash) {
            throw "Native file mismatch: $name"
        }
    }

    $cli = Join-Path $output 'tfs.exe'
    $gui = Join-Path $output 'TfsDesktop.exe'
    if (!(Test-Path -LiteralPath $gui -PathType Leaf) -or
        (Get-FileHash -LiteralPath $cli).Hash -ne (Get-FileHash -LiteralPath 'target/release/tfs.exe').Hash) {
        throw 'Missing executable or CLI copy does not match the Rust build.'
    }
    $startup = Start-Process -FilePath $gui -ArgumentList '--smoke-test' -PassThru -WindowStyle Hidden
    if (!$startup.WaitForExit(15000) -or $startup.ExitCode -ne 0) {
        throw "WinUI startup failed. See $output\startup-test.log"
    }
    dotnet run --project (Join-Path $PSScriptRoot 'tests/AdapterSmoke.csproj') -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Offline drive adapter test failed.' }
    Write-Output "Ready: $gui"
}
finally {
    Pop-Location
}
