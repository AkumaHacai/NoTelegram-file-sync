# TDLib для Windows x64 и ARM64

Для ARM64 используется [tdlib.native.win-arm64 1.8.71](https://www.nuget.org/packages/tdlib.native.win-arm64/1.8.71). Запустите `.\tools\prepare-tdlib.ps1 -Arch arm64`. Библиотеки попадут в `target/tdlib-arm64`. Хеши обеих архитектур закреплены в скрипте и в загрузчике Rust. Готовые пакеты NoTFS содержат библиотеки Visual C++ своей архитектуры.

## Подготовка x64

Для локального испытания NoTFS закреплён пакет [tdlib.native.win-x64 1.8.71](https://www.nuget.org/packages/tdlib.native.win-x64/1.8.71). Это сторонняя сборка ForNeVeR из открытых исходников TDLib. Проверку можно повторить без учётной записи Telegram и запуска DLL.

## Установка в этот проект

Нужны Windows x64, PowerShell и .NET SDK с [dotnet nuget verify](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-nuget-verify). Проверено с SDK 10.0.300. Выполнить из корня проекта в доверенном каталоге, доступном для записи только его владельцу.

```powershell
& .\tools\prepare-tdlib.ps1
$env:TFS_TDJSON = (Resolve-Path -LiteralPath .\target\tdlib\tdjson.dll).Path
```

[Скрипт подготовки](../tools/prepare-tdlib.ps1) скачивает конкретный пакет с NuGet.org и проверяет его подпись, отпечаток сертификата и SHA-256. В каталог `target/tdlib` извлекаются четыре библиотеки и лицензия Boost. Пакет остаётся там для повторной проверки. При несовпадении хеша уже существующий файл остаётся на месте, установка останавливается. Используется только список разрешённых имён. Скрипт отклоняет посторонние DLL в этом каталоге.

Переменная `TFS_TDJSON` действует в текущем сеансе PowerShell. Установка в PATH или системный каталог не требуется. Для загрузки DLL процессу нужны библиотеки Microsoft Visual C++ x64, включая `MSVCP140.dll`, `VCRUNTIME140.dll` и `VCRUNTIME140_1.dll`. Скрипт не устанавливает их и не меняет параметры Windows. После очистки `target` потребуется повторная подготовка.

## Происхождение

- В метаданных NuGet указан репозиторий [ForNeVeR/tdlib.native, ревизия bf0b584](https://github.com/ForNeVeR/tdlib.native/tree/bf0b58465b97b1749bbfc1e556db1a87db78feef). [Сценарий сборки Windows](https://github.com/ForNeVeR/tdlib.native/blob/bf0b58465b97b1749bbfc1e556db1a87db78feef/windows/build.ps1) использует CMake Release x64 и зависимости из vcpkg.
- Подмодуль `td` этой ревизии указывает на [официальный коммит TDLib 1.8.71](https://github.com/tdlib/td/commit/f10611ee1f03f91ddae8185483a1ccfd3d664668). Внутри бинарного файла присутствует та же строка `f10611ee1f03f91ddae8185483a1ccfd3d664668`. [Схема td_api.tl для этой сборки](https://github.com/tdlib/td/blob/f10611ee1f03f91ddae8185483a1ccfd3d664668/td/generate/scheme/td_api.tl).
- Подтверждена подпись репозитория NuGet.org от Microsoft. Владелец пакета — ForNeVeR. Отпечаток SHA-256 сверяется с [перечнем сертификатов NuGet.org](https://api.nuget.org/v3-index/repository-signatures/5.0.0/index.json). Проверка подтверждает целостность опубликованного пакета. Авторство сборки Telegram и побитовое совпадение с самостоятельной сборкой из исходников не подтверждены.

| Объект | SHA-256 |
|---|---|
| Сертификат NuGet | `1f4b311d9acc115c8dc8018b5a49e00fce6da8e2855f9f014ca6f34570bc482d` |
| tdlib.native.win-x64.1.8.71.nupkg | `4135db43a402731a03316fcf3bec24859b6cd41a9a91ad077762e847f7ef1f9c` |
| tdjson.dll | `468a07d3d597f602d9fadf8233d7b95058320a018672f19b4b61e863bd3c9879` |
| libcrypto-3-x64.dll | `4af95f1d619da2b541e8a4ad2a9536df7ecbb305d7c03d45757fa1994bdbe6cd` |
| libssl-3-x64.dll | `950c90e9989068fbf471c474dffb2ce0dd9e2b49c5adbd6218430910c04abe43` |
| libz.dll | `474a109ac4d001296e54b6a792d78f7b0aee11ec1b0cf5bed5411b15e6b4574b` |

## Проверки и выпуск

13 декабря 2026 года проверены чистая и повторная подготовка, отказ при изменённой копии пакета и отказ при изменённой копии DLL. Статический анализ через `dumpbin` подтвердил архитектуру x64 всех четырёх библиотек, таблицы зависимостей и наличие экспортов `td_create_client_id`, `td_execute`, `td_receive`, `td_send` у tdjson. Успешная подготовка библиотеки не подтверждает подключение к Telegram.

Для пакета указана лицензия `BSL-1.0 AND Apache-2.0 AND Zlib`. [Скрипт упаковки](../tools/package-notices.ps1) включает в MSI и ZIP уведомления по [TDLib](https://github.com/tdlib/td/blob/f10611ee1f03f91ddae8185483a1ccfd3d664668/LICENSE_1_0.txt), [OpenSSL](https://github.com/openssl/openssl/blob/openssl-3.6.5/LICENSE.txt) и [zlib](https://zlib.net/zlib_license.html). Исходный файл LICENSE.txt из NuGet содержит только Boost Software License. [Сведения о компонентах и лицензиях](../THIRD_PARTY_NOTICES.md) нужно сверять при обновлении пакета.

Для обновления заново проверить владельца, исходники, подмодуль TDLib, сертификат, версии OpenSSL и zlib, схему API, состав пакета и контрольные суммы. Изменять версию и хеши совместно с проверками загрузчика. Выпуск собственных бинарных сборок требует отдельной сборки и контроля зависимостей.
