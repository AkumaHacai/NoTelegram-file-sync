![NotTelegram File Sync](brand/github-banner.png)

[English](README.md) · [Русский](README.ru.md) · [فارسی](README.fa.md) · [简体中文](README.zh-CN.md)

# Windows 上的 Telegram 文件同步与加密备份

NotTelegram File Sync（NoTFS）是用 Rust、TDLib 和 WinUI 3 开发的非官方 Windows 桌面客户端。你可以将文件夹连接到 Telegram 的“收藏夹”、你管理的群组或你的私密频道。

**Windows 11 x64 和 ARM64 · Alpha 测试版**

[下载 MSI 安装包或 ZIP 便携版](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/latest)。Intel 和 AMD 电脑请选择 x64，Windows on Arm 请选择 ARM64。文件未签名，请先对照 `SHA256SUMS.txt` 核对 SHA-256。安装后从开始菜单启动，或将 ZIP 完整解压后运行 `TfsDesktop.exe`。

从 0.3.0 版开始，NoTFS 会在启动时检查 GitHub 上的公开正式版本。你可以选择安装更新、在 GitHub 上打开、跳过此版本或稍后处理。通过**设置 → 检查更新**也能查看已跳过的版本。要继续使用便携版，请手动下载 ZIP。

请先用几个文件的副本试用，并独立保存重要数据。普通上传、同步和按需下载不会额外加密文件。群成员可以看到文件内容和相对路径。只有备份模式会在上传前加密快照。

| 目标 | 操作 |
|---|---|
| 发送或取回单个文件 | 选择上传或下载。直接打开的是临时副本。 |
| 保留本地文件并上传更改 | 启动同步。程序运行时每分钟检查一次。群组只接收上传，删除操作不会同步。 |
| 恢复文件的早期版本 | 右键单击文件，选择 **版本历史记录**。Shadow Backup 可以下载副本，也可以将旧版本恢复为新版本。之前的版本均会保留。 |
| 节省 NTFS 磁盘空间 | 选择文件夹并确认上传。程序下载并核对文件后释放本地空间。在资源管理器中首次读取时，程序会下载整个文件。 |
| 保留某个时间点的文件夹 | 手动创建加密备份。原文件保留在电脑上。 |

![按需文件示意图。上传、验证、打开文件，然后将修改保存为新版本。](brand/files-on-demand.gif)

## 从源码构建

安装 .NET 10 SDK、Rust MSVC 工具链、Visual Studio C++ 生成工具和 Windows SDK。再次构建前请关闭应用。

```powershell
git clone https://github.com/AkumaHacai/NoTelegram-file-sync.git
cd NoTelegram-file-sync
.\desktop\build.ps1
.\desktop\out\TfsDesktop.exe
```

1. 保留整个 `desktop/out` 目录。获取自己的 [Telegram API ID 和 API Hash](https://core.telegram.org/api/obtaining_api_id)。用手机上的 Telegram 扫描二维码，按提示输入两步验证密码。
2. 先在收藏夹试传一个文本文件，下载后核对内容。通过 **+** 选择已有聊天，或为文件夹创建私密群组或频道。NoTFS 不会邀请其他人或开启自动删除。你确认后，NoTFS 会通过你的账号发送文件。仅比较文件夹不会上传数据。
3. 同步时，超过 1.99 GB 的文件会自动分卷，Premium 用户的分卷上限为 3.99 GB。请保留所有分卷和 `.tfsjoin` 目录文件。
4. 按需下载和上传修改需要保持应用运行。保存修改后会生成新版本。使用释放空间命令，避免删除未上传的修改。重新启动应用并登录同一账户后，按需文件夹会重新连接。普通同步需要重新启动。

每个聊天同时只能连接一个文件夹。请为第二个文件夹创建单独的聊天。Telegram 在同一聊天中显示所有文件。换电脑后，只有在确认同名文件夹是原文件夹时，才应继续使用其历史记录。

## 在新电脑上恢复文件夹

启用资源管理器集成后，打开 **NotTelegram File Sync → 聊天名称**。在 NoTFS 运行时，双击自己的文档即可下载并用默认应用打开。在此处的编辑仅保存在本机。要上传修改，请在已连接的云文件夹中编辑。

登录后打开 **Telegram 文件夹**，选择当前聊天或 **选择其他聊天…**，选择发送者并点击 **恢复**。默认情况下，NoTFS 运行时打开文件才会下载。如需离线访问，请选中 **全部下载到此电脑**。

群成员可通过自己能看到的原始消息恢复独立副本。修改仅保留在本机。再次恢复可获取新版本。同步消息中没有记录的空文件夹和缺少路径的文件无法还原。

## 恢复备份

创建备份前，请单独保存 `.tfskey`。如果把密钥存入 Telegram，请同时保留 `.tfswrapped` 消息和独立的备份密码。检查文件数量和跳过的项目后再发送备份。请在原聊天中保留 `.tfsbackup` 和所有 `.tfspart` 文件。

使用同一账户打开原聊天，进入备份列表，选中快照并点击恢复。提供密钥或备份密码，选择父目录并核对新文件夹中的文件。只能备份不含云端文件的本地文件夹。每个聊天可连接一个文件夹。断开时可选择下载所有仅限云端的文件，或在重新连接后再打开它们。

[测试记录](docs/status.md) · [英文说明](README.md) · [Apache-2.0 许可证](LICENSE)
