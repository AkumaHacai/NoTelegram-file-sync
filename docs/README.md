# NoTFS documentation / Документация NoTFS

[English](../README.md) · [Русский](../README.ru.md) · [فارسی](../README.fa.md) · [简体中文](../README.zh-CN.md)

## Using NoTFS

The four guides above cover installation, sign-in, a first transfer, folder schedules, Telegram proxies, files on demand and recovery. Start with disposable copies. The detailed Windows and engineering guides are in Russian.

| What you need | Where to look |
| --- | --- |
| Save file versions, schedule backups or connect via a proxy | [Folder settings](../README.md#file-versions-and-full-backups) · [Telegram proxy](../README.md#connect-through-a-proxy) · [Live test](status.md#live-telegram-test) |
| Understand access and storage | [Account, files, keys and network requests](../PRIVACY.md) · [Report a security problem](../SECURITY.md) |
| Check whether a workflow has been tested | [Current results and limits](status.md) · [Clean-profile recovery test](recovery-test.md) |
| Plan a change or test a release | [Technical plan through 1.0 in Russian](technical-plan.md) · [How to record test results](technical-plan.md#протокол-проверки) |
| See what changed or help out | [Changelog](../CHANGELOG.md) · [Roadmap](../ROADMAP.md) · [Contributing](../CONTRIBUTING.md) · [Code of conduct](../CODE_OF_CONDUCT.md) |
| Build and verify Windows packages | [Build](../CONTRIBUTING.md#build-on-windows) · [Release checklist](release.md) · [Component notices](../THIRD_PARTY_NOTICES.md) |

## Работа в Windows

- [Расписание папок и копий](desktop.md#расписание-папок) · [Прокси Telegram](desktop.md#прокси-telegram) · [Результаты проверки](status.md#что-проверяли)
- [Установка и вход](desktop.md#установка-готовой-версии) · [Выбор чата](desktop.md#выбор-и-создание-чата) · [Папка на ПК](desktop.md#как-выбрать-папку-на-пк)
- [Режим облака на NTFS](desktop.md#режим-облака) · [Проводник и папки](desktop.md#проводник-и-папки) · [Если передача прервалась](desktop.md#если-синхронизация-прервалась) · [Если файл занят](desktop.md#если-файл-занят)
- [Предыдущие версии файлов](desktop.md#shadow-backup-и-история-версий) · [Возврат папок из Telegram](desktop.md#папки-из-telegram) · [Зашифрованные копии](desktop.md#backup-и-восстановление)
- [Расписание](desktop.md#расписание-и-проверка-копий) · [SQLite](desktop.md#открытая-sqlite) · [Серверные базы](desktop.md#экспорт-работающей-серверной-базы)

## Устройство и проверка

В [техническом плане до 1.0](technical-plan.md) для каждой версии собраны готовые функции, оставшиеся задачи и тесты с ожидаемыми результатами.

| Тема | Документы |
| --- | --- |
| Как данные попадают в Telegram | [Документы и кэш](drive.md) · [TDLib и авторизация](tdlib.md) · [Происхождение и проверка DLL](tdlib-build.md) |
| Локальный архив | [Команды CLI](archive-cli.md) · [Формат TFS v1](format.md) · [Замеры сжатия](benchmark.md) |
| Испытания и ограничения | [Сводка](status.md) · [Синхронизация в Telegram](sync-validation.md) · [Занятые файлы и базы](locked-files-validation.md) |

## Архив проектных решений

Исторические материалы помогают понять замысел. Состав текущей версии смотрите в [руководстве](desktop.md), приоритеты — в [плане развития](../ROADMAP.md).

- [Исходный план](plan.md) · [Архитектура архивов](architecture.md) · [Предложение по интеграции с Windows](windows.md) · [Исследование Telegram API](telegram.md)
- [Первый прототип](stage-1.md) · [Второй этап](stage-2.md) · [Обзор 14 декабря в дереве v0.7.0](https://github.com/AkumaHacai/NoTelegram-file-sync/blob/v0.7.0/docs/status.md)
