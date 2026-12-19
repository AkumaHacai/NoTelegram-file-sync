# Reporting a security issue in NoTFS

Report unexpected access to files, exposed credentials, sending to the wrong chat, unsafe restoration or an update integrity problem privately. Use synthetic data for any steps that reproduce the problem.

1. Look for **Security → Report a vulnerability** on [the repository](https://github.com/AkumaHacai/NoTelegram-file-sync/security). Use it if available.
2. During private testing, contact the maintainer through the same private channel used to arrange access. If private reporting is unavailable and you have no existing contact, [open an issue](https://github.com/AkumaHacai/NoTelegram-file-sync/issues/new) asking only for a private contact. **Do not post the report or attachments there.**
3. In the private report, give the NoTFS version, installation type, Windows build and architecture, affected feature, expected and actual behaviour, and a minimal example. State whether a file was uploaded, overwritten or left inaccessible. Keep the details private while a fix is being prepared.

Never send a Telegram login code, QR image, API hash, two-step password, session folder, backup key, recovery password, database dump or actual chat export. Replace paths and account details with examples. The [data guide](PRIVACY.md) lists local files that may contain sensitive information.

## Versions and scope

NoTFS is an alpha. Fixes target the current development branch and the next tested build. Older alpha versions have no separate maintenance branches. Reports about the latest available release and the current source are both welcome.

The main areas are Telegram session access, chat selection and sender checks, local files and placeholders, archive recovery, scheduled jobs and updates. Only test with accounts, machines and data you control. Respect [Telegram’s API terms](https://core.telegram.org/api/terms).

## If something goes wrong

- If you suspect unwanted account access, revoke the NoTFS session in the official Telegram app under **Settings → Devices**. Closing the NoTFS window leaves the session active.
- If a transfer targets the wrong destination, stop it. Review messages already sent with the official Telegram client. Cancelling an operation does not retract earlier uploads.
- For a recovery failure, keep the originals, the chat messages and all key files. Pause writes to the affected folder. A visible placeholder alone does not establish that the contents are available offline.

## По-русски

Если обнаружили утечку, ошибку выбора чата или риск потери данных, сообщите об этом приватно через **Security → Report a vulnerability**, если кнопка доступна. Во время закрытого теста используйте канал связи, через который получили приглашение. В открытой задаче можно только попросить контакт для приватного сообщения. Подробности, реальные имена, коды входа и ключи там не публикуйте. Укажите версию программы, сборку Windows, режим работы и шаги на вымышленных данных.
