# Навыки для разработки NotTelegram File Sync

Навыки находятся в [каталоге проекта](../.agents/skills/). [Codex ищет проектные навыки в .agents/skills](https://developers.openai.com/codex/skills). Новые навыки становятся доступны со следующего запроса в этом репозитории. Глобальные настройки не менялись. Для сборки и запуска TFS навыки не требуются. Impeccable и UI UX Pro Max установлены только в рабочей копии. В таблице приведены ссылки на исходные версии.

| Навык | Применение | Источник и лицензия |
|---|---|---|
| [rust-best-practices](../.agents/skills/rust-best-practices/SKILL.md) | Проверка владения данными, лишних копирований блоков, обработки ошибок, тестов и измерений производительности | [Apollo GraphQL, версия 1.1.2, ревизия 02e1fc5](https://github.com/apollographql/skills/tree/02e1fc572a830921a7109d34b566289d05117389/skills/rust-best-practices), [MIT](../.agents/skills/rust-best-practices/LICENSE) |
| [security-threat-model](../.agents/skills/security-threat-model/SKILL.md) | Моделирование угроз по прямому запросу. Начать с доверия к содержимому архива, обработки путей, хранения ключа и безопасного восстановления | [OpenAI, ревизия 49f948f](https://github.com/openai/skills/tree/49f948faa9258a0c61caceaf225e179651397431/skills/.curated/security-threat-model), [Apache-2.0](../.agents/skills/security-threat-model/LICENSE.txt) |
| [humanizer](../.agents/skills/humanizer/SKILL.md) | Редактура английских текстов с сохранением фактов. Помогает удалять рекламные и шаблонные обороты | [Siqi Chen, версия 3.1.0, ревизия 225a6f3](https://github.com/blader/humanizer/tree/225a6f39ac85f76ee48dbad772ea4abe4ed6c9d8), [MIT](../.agents/skills/humanizer/LICENSE) |
| Impeccable | Упрощение главного окна, движение, проверка переведённого интерфейса | [pbakaus, 6a5c946](https://github.com/pbakaus/impeccable/tree/6a5c946804d4429fbc04662917b5f1d1cd276be9/.agents/skills/impeccable), Apache-2.0 |
| UI UX Pro Max | Проверки доступности, направления текста и контраста | [Next Level Builder, dc79809](https://github.com/nextlevelbuilder/ui-ux-pro-max-skill/tree/dc798091282c826f85948d65968ac75492e62b9d/.claude/skills/ui-ux-pro-max), MIT |

## Примеры запросов

- `$rust-best-practices Проверь чтение блоков и покрытие тестами для неполного последнего блока. Не устанавливай дополнительные инструменты.`
- `$security-threat-model Подготовь модель угроз локального восстановления TFS из недоверенного архива. Отдельно проверь границы записи на диск и защиту ключа.`
- `$humanizer Проверь английский README. Сохрани команды и подтверждённые факты.`

## Проверка и обновление

Проверены инструкции, состав справочных материалов и метаданные. Файлы установленных навыков сверены с идентификаторами Git-объектов указанных ревизий. Навык Humanizer установлен из двух текстовых файлов с указанием лицензии. Справочник Rust содержит примеры установки инструментов через Cargo. Они не запускались.

При обновлении выбрать конкретную ревизию, сравнить содержимое с сохранённой копией и повторно проверить лицензию, инструкции, исполняемые файлы и ссылки. При локальной установке всегда указывать каталог проекта. Автоматического обновления нет.

Для будущей разработки окна рассмотрен [winui-app](https://github.com/openai/skills/blob/49f948faa9258a0c61caceaf225e179651397431/skills/.curated/winui-app/SKILL.md). Пока отложен. Сценарий подготовки среды включает команду `winget configure`, которая способна менять конфигурацию компьютера.
