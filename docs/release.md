# Preparing a NoTFS Windows release

Treat source visibility and distribution of binaries as separate decisions. The following steps prepare and test a candidate. They do not create a tag, publish a release or change repository visibility.

[Build instructions](../CONTRIBUTING.md#build-on-windows) · [Test record](status.md) · [Clean-profile recovery](recovery-test.md) · [Third-party notices](../THIRD_PARTY_NOTICES.md) · [Кратко по-русски](#перед-выпуском)

## Before making source public

- [ ] Review all branches, tags and author metadata, including email addresses. Inspect Git history, release notes, download packages, workflow runs, logs, artifacts and any existing discussions or attachments. GitHub documents the [consequences of a visibility change](https://docs.github.com/en/repositories/managing-your-repositorys-settings-and-features/managing-repository-settings/setting-repository-visibility). A private release in the repository also needs review before opening the repository.
- [ ] Scan for credentials, sessions, key material, dumps, user paths and test chat data. Check findings manually against synthetic fixtures. If a real secret is found, revoke or rotate it before further distribution. Agree on any history changes with collaborators.
- [ ] Check the [project license](../LICENSE), native redistribution rights and notices for all included components, including earlier builds. Resolve omissions for older assets before they become public. Keep any permission records private.
- [ ] Check [contribution instructions](../CONTRIBUTING.md), [issue forms](../.github/ISSUE_TEMPLATE), [security contact](../SECURITY.md) and [code of conduct](../CODE_OF_CONDUCT.md). Once available, enable and verify [private vulnerability reporting](https://docs.github.com/en/code-security/how-tos/report-and-fix-vulnerabilities/report-privately).
- [ ] Check the GitHub description, topics, [social preview](../brand/github-social-preview.png) and the four language guides. The [updater](../desktop/Updates.cs) uses `AkumaHacai/NoTelegram-file-sync` and rejects repository redirects. Keep this address stable.

## Before distributing the client

1. Review the [Telegram API terms](https://core.telegram.org/api/terms) for the actual features in the build. Record the decision on basic client functionality, user consent and messages produced by a specialized file client under sections 1.3–1.4. Check official-client behaviour with the files and metadata that NoTFS sends.
2. Resolve application registration under sections 2.1–2.4. This alpha asks users to [obtain API credentials](https://core.telegram.org/api/obtaining_api_id). Confirm the registration model for a distributed app. Keep API credentials, account state and signing keys out of Git and build logs. Use the NoTFS title and icon and identify the unofficial client and Telegram API usage on first launch and in listings.
3. For section 3.3, check [official sponsored message support](https://core.telegram.org/api/sponsored-messages) for each channel access path, including private channels. Restrict channel access in the distributed build if the requirements cannot be met. A successful TDLib login does not resolve these questions.
4. Record the answers and supporting evidence before distribution. Document data flows and open limitations in [Privacy](../PRIVACY.md) and the release notes.
5. The maintainer [confirmed clean-profile recovery](recovery-test.md#results) for all three key locations. Repeat the test when the backup format, key handling or restore path changes. Repeat file eviction, editing, interruption, reconnect and **Download and disconnect** on an isolated NTFS folder. Keep the originals and verify contents offline after disconnection. Never use a user's only copy.

## Build the candidate

Set the same `X.Y.Z` in [Cargo.toml](../Cargo.toml), [TfsDesktop.csproj](../desktop/TfsDesktop.csproj) and `X.Y.Z.0` in [app.manifest](../desktop/app.manifest). Refresh [Cargo.lock](../Cargo.lock) for the version change. Set the desktop `VersionSuffix` to `pre.N` for a preview and remove it for a stable release. The title and Git tag show the suffix. MSI versions and package filenames stay numeric. Run the [normal checks](../CONTRIBUTING.md#check-a-change) and applicable [extended checks](status.md#extended-local-checks) from a clean checkout. Record the commit and tool versions.

### GitHub Actions

Run **Check Windows installers** manually on the selected commit's branch or an existing matching tag. Leave the **Published tag** field empty. This builds from the selected ref, compares each installer with the staged files, checks the portable app and tests MSI install, startup, upgrade from the previous release when available, and removal. The two jobs run on separate [GitHub Windows runners](https://docs.github.com/en/actions/reference/runners/github-hosted-runners). No Telegram credentials are used.

For upgrades from 0.7.3 or later, the candidate check uses the installed desktop libraries to write synthetic settings, proxy preferences and schedules before the upgrade and read them back afterwards. It uses no Telegram login.

Windows Installer compares three numeric fields. Starting with the next builds after 0.8.0-pre.3 and 0.9.0-pre.1, [the packaging rule](../tools/msi-version.ps1) encodes the third field as patch × 100 plus the preview number (1 through 98), or 99 for a final build. Upgrading 0.9.0-pre.3 to 0.9.0 changes MSI ProductVersion from 0.9.3 to 0.9.99. The 0.9.1 installer uses 0.9.199 and 0.9.2 uses 0.9.299. Upgrading from 0.9.3-pre.1 to 0.9.3 changes 0.9.301 to 0.9.399. The 0.9.4 MSI upgrades 0.9.399 to 0.9.499. The 0.9.5 MSI upgrades both 0.9.499 (0.9.4) and 0.9.501 (0.9.5-pre.1) to 0.9.599. The 0.9.6 MSI upgrades 0.9.599 to 0.9.699. The 0.9.7 MSI uses 0.9.799 and also tests the jump from 0.9.499. A patch without its own preview also checks the latest public preview in the same minor series. The public version, release tag, file names and UpgradeCode keep their existing formats. Run `./tools/test-msi-version.ps1` to check the ordering and bounds.

The installer workflow checks the latest earlier stable release and the latest published preview for the same version. Enable `restore_preview` to include the archived 0.8.0-pre.3 candidate while its pinned Actions artifacts exist. The workflow checks the synthetic profile, exactly one registration and every installed file against the portable ZIP. A separate MSI using the same payload and the final installation number exercises upgrade, downgrade rejection, repair and removal. Only the original candidate files may be published. Install previews manually.

Packages stay on the disposable runners unless the optional one-day retention setting is selected. If retained, each architecture has a separate artifact and checksum list. Verify the commit of both runs, preserve each list and compare the extracted packages before assembling a single distribution directory. Use a matching reviewed tag for final builds.

Entering an existing `vX.Y.Z` or `vX.Y.Z-pre.N` in **Published tag** instead downloads and tests that release's MSI. The same check runs after a release is published. The [workflow](../.github/workflows/installer.yml) has read-only repository access. It cannot publish a release.

### Local PowerShell

Keep the WiX CLI and the two DTF projects pinned separately. Both projects use [DTF 5.0.2](https://github.com/wixtoolset/wix/blob/v5.0.2/src/dtf/SfxCA/SfxUtil.cpp#L227-L246). For a per-user upgrade, verify that the guard runs before the transaction without writing beside the custom action DLL. An elevated runner can hide [the earlier extraction failure](https://github.com/wixtoolset/issues/issues/8078).

Use PowerShell 7.2+, WiX CLI 4.0.6, the matching Microsoft C++ redistributable directories and the [Windows build prerequisites](../CONTRIBUTING.md#build-on-windows). The example assumes a Developer PowerShell with the ARM64 toolchain installed. The CRT directory may be `Microsoft.VC143.CRT` or `Microsoft.VC145.CRT` depending on Visual Studio. Use a fresh output directory for each candidate.

```powershell
rustup target add aarch64-pc-windows-msvc
dotnet tool install wix --version 4.0.6 --tool-path target/wix
$dist = Join-Path $PWD "target/candidate-$([guid]::NewGuid())"
foreach ($arch in 'x64','arm64') {
    $crt = Get-Item "$env:VCToolsRedistDir\$arch\Microsoft.VC14*.CRT" -ErrorAction Stop
    .\tools\package.ps1 -Arch $arch -Crt $crt.FullName -Wix .\target\wix\wix.exe -Destination $dist
}
Get-Content "$dist\SHA256SUMS.txt"
```

On repeat builds reuse the verified WiX installation. The [packaging script](../tools/package.ps1) checks the selected CRT signatures, MSI product name, version and shortcut, and compares extracted files with the staged payload. [License collection](../tools/package-notices.ps1) reads Cargo metadata and NuGet restore results. Review the actual text for the resolved versions when a dependency changes.

## Check the final files

- [ ] Expect exactly `NoTFS-X.Y.Z-win-x64.msi`, `NoTFS-X.Y.Z-win-x64.zip`, the matching ARM64 pair with `arm64` in their names and `SHA256SUMS.txt`. Verify all four SHA-256 values independently with `Get-FileHash`. Check the license files, absence of credentials and absence of local user paths.
- [ ] The current pipeline produces **unsigned** packages. The alpha can ship without a publisher certificate. State this clearly and document potential [SmartScreen warnings and Smart App Control restrictions](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/smartscreen-reputation). SHA-256 detects a mismatch with the listed bytes. It cannot establish the publisher's identity. If adding [Windows signing](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/smartscreen-reputation), sign executables before packaging and the MSI before computing final hashes. Retest the exact files to distribute.
- [ ] On each architecture, verify a new profile and an upgrade from the previous MSI. Test the Start shortcut, retained settings, Explorer integration, protocol links, backup selection and rollback using disposable data. Verify sign-out, session revocation and uninstall separately.
- [ ] Record tested platforms, skipped tests, known limitations, key requirements, migration advice and checksum instructions in the [changelog](../CHANGELOG.md) and release notes. Confirm the chosen release channel. The updater only accepts a newer, non-draft, non-prerelease `vX.Y.Z` from [GitHub's latest release endpoint](https://docs.github.com/en/rest/releases/releases#get-the-latest-release), with the expected MSI and digest. Use a direct tag link for a prerelease.
- [ ] Stop for the maintainer's explicit decision on visibility and distribution. After any future public launch, verify all links, downloads and the updater signed out of GitHub. Test private reporting from a non-maintainer account.

## Перед выпуском

Проверка кода, открытие репозитория и публикация установщиков — отдельные действия. Перед открытием проверьте историю, старые выпуски, журналы Actions и уведомления о лицензиях. Перед распространением клиента уточните правила регистрации приложения и доступа к каналам Telegram. Автор проверил [восстановление на чистом профиле](recovery-test.md#results) для всех трёх мест хранения ключа. Проверяйте его заново при изменении формата, работы с ключами или восстановления. Перед выпуском проверьте отключение папки без потери файлов.

Для проверки без публикации выберите **Check Windows installers** и оставьте поле опубликованного тега пустым. По умолчанию файлы сборки останутся на временных машинах. Проверьте обе архитектуры, контрольные суммы и обновление с предыдущей версии. Альфа-сборки можно распространять без подписи издателя с явным предупреждением о возможных ограничениях Windows.
