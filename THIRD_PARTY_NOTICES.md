# Third-party components in NoTFS

NoTFS is distributed under [Apache-2.0](LICENSE). The following components have their own licensing terms.

For **Windows releases 0.2.0 through 0.7.0**, download the [supplementary notices for x64 and ARM64](https://github.com/AkumaHacai/NoTelegram-file-sync/blob/main/licenses/windows-0.2.0-0.7.0.txt) alongside your MSI or ZIP. The original packages and checksums are unchanged.

Starting with 0.7.1, the packaging script collects notices for the chosen architecture in **THIRD-PARTY-NOTICES.txt** next to the executable. Development-only tools are not required to run the application.

| Component | Origin and license information |
| --- | --- |
| TDLib | [tdlib.native.win-x64](https://www.nuget.org/packages/tdlib.native.win-x64/1.8.71) or [tdlib.native.win-arm64](https://www.nuget.org/packages/tdlib.native.win-arm64/1.8.71), version 1.8.71. The [TDLib license](https://github.com/tdlib/td/blob/f10611ee1f03f91ddae8185483a1ccfd3d664668/LICENSE_1_0.txt) is also in `tdlib/LICENSE.txt`. |
| OpenSSL | The TDLib packages contain libcrypto and libssl 3.6.5. [Upstream Apache-2.0 license](https://github.com/openssl/openssl/blob/openssl-3.6.5/LICENSE.txt). |
| zlib | The native packages include libz 1.4. [Upstream copyright and license](https://github.com/madler/zlib/blob/v1.4/LICENSE). |
| WiX Toolset DTF | The MSI contains [DTF 5.0.2](https://www.nuget.org/packages/WixToolset.Dtf.CustomAction/5.0.2) for the setup interface and the check for files in use during upgrades. The [Microsoft Reciprocal License](tools/setup/WiX-LICENSE.txt) is included in `THIRD-PARTY-NOTICES.txt`. |
| Rust components | The exact versions are in Cargo.lock. The bundle lists Cargo registry components and their license files for the CLI dependency tree, including build dependencies. See also the [Rust standard library](https://github.com/rust-lang/rust/blob/master/COPYRIGHT). |
| SQLite and Zstandard | rusqlite uses bundled [SQLite](https://www.sqlite.org/copyright.html). zstd-sys packages [Zstandard](https://github.com/facebook/zstd). |
| .NET and Windows App SDK | The self-contained application includes the .NET runtime, WinUI and Windows App SDK dependencies. Package versions are recorded in the .NET dependency manifest and desktop/packages.lock.json. The bundle includes upstream package notices and licenses. |
| Windows SDK and Visual C++ | Microsoft’s [Windows SDK terms](https://aka.ms/WinSDKLicenseURL) and [Visual C++ redistribution terms](https://learn.microsoft.com/en-us/cpp/windows/redistributing-visual-cpp-files) apply to the corresponding components. |

When changing a dependency, review its license and any bundled native libraries. Verify the notices in the MSI and ZIP before distribution. The presence of an automated inventory alone does not establish redistribution rights.
