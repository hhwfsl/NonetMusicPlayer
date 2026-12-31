# NonetMusicPlayerCli

本项目由 AI 完成，尚未经过人工代码 review；测试仅在 Windows 进行，macOS/Linux 未经实机验证。

独立的纯命令行音乐播放器，当前版本 **0.4.1-beta**。与 Nonet 桌面播放器共享核心逻辑，但不依赖窗口，使用独立数据和播放会话。

在同一会话中用 `music query global "关键词"` 搜索歌曲、歌单、艺术家和已启用的音源。`player gapless on` 开启无缝播放，暂停与继续自动淡出淡入。`sleep start 30` 在 30 分钟后退出 CLI，`sleep status` 查看剩余时间，`sleep cancel` 取消。一次性命令需要加 `--stay` 保持会话。

本版同步互听歌单描述、封面缓存和本机插件音频转发，远端歌单出现在 TUI 与 `playlist list`；使用 `peer:<设备ID>:<歌单ID>` 读取曲目和播放。音乐、专辑、艺术家及本地搜索包含在线设备歌曲，断开后撤掉投影；个人收藏和历史统计保留。未收藏的互听歌曲也累计时长和小时图表，提供端仅转发不记账。远端来源只读，可管理自己的歌单引用和播放队列。

`music info <歌曲ID>` 按已有数据补充文件大小/格式、修改时间、编码、码率、采样率、位深、声道及年份/曲目/碟号/作曲者等；缺失项隐藏，不额外请求云端。

`playlist follow/sync/unfollow` 管理平台只读订阅，`music share` 输出公开歌曲链接。`updates check` 检查当前 CLI 版号，`updates install -y` 校验并启动更新，完成后重新运行即可。GitHub REST API 限流时，更新命令会使用公开发布源及其 SHA-256 清单。详见 [CLI 使用说明](../../docs/CLI.md)。

## 启动

使用 `nonet plugins check-updates [插件ID]` 检查插件版本，使用 `nonet plugins update <插件ID>` 安装已确认的更新。`nonet data info` 显示有效目录，`nonet data backup-directory <目录>` 设置备份位置。

发布程序为 `nonet.exe`（Windows）或 `nonet`（Linux/macOS）。PowerShell 在所在目录输入 `.\nonet.exe`，CMD 输入 `nonet`，Linux/macOS 输入 `./nonet`。保留发布文件夹内所有运行文件；将整个目录加入用户 PATH 后可在任意终端直接输入 `nonet`，无需系统 Shell 扩展或脚本包装。

```text
nonet help
nonet playlist list
nonet player play "song.flac"
nonet settings set terminalScrollbackLines 1000
```

不带参数启动交互会话。在 `nonet $ ` 提示符后可直接输入 `help`、`player pause` 等命令并回车，也可保留 `nonet` 前缀。危险操作在终端确认，或用 `--yes` / `-y` 确认、`--no` / `-n` 取消。命令分类不加 `--`，旧点号语法不支持。

ANSI 终端默认启动 TUI：Tab / Shift+Tab 切换音乐、歌单、最近、统计、插件、终端、帮助、设置、队列、搜索和设备互听。↑↓ 选择，Enter 浏览或播放，空格暂停/继续；队列/歌单 Ctrl+↑↓ 调整顺序，搜索页 S 查询、L 下一页。Ctrl+K 打开全部 CLI 操作的键盘菜单；破坏性操作用 Y 确认，Enter / N / Esc 取消。

只在“终端”栏目输入共享命令；↑↓ 调取命令历史，PgUp/PgDn 回看日志，Ctrl+L 清屏。Ctrl+D 或终端中的 `exit` 退出。没有 F1–F7 快捷分页；窄终端会优先显示当前导航栏目。详细键盘表见 CLI.md。

`--tui` 显式启用 ANSI TUI，`--repl` 使用普通滚动式 REPL，`--no-tui` / 管道 / `TERM=dumb` 使用逐行模式。TUI 退出恢复原终端屏幕；REPL 保留可复制的滚动输出。历史默认 1000 行、最高 10000；外层终端字体及缓存由终端自身控制。日志显示筛选不改变磁盘日志。

默认数据位于程序旁 Data；禁止指定桌面版 Data。无图形环境中，非音频操作不要求音频设备；播放仍需本机音频服务。macOS/Linux x64 包待实机验证。

持续播放使用 `nonet --stay player play "song.flac"`。脚本使用 `nonet --json playlist list`；输出为 UTF-8 JSON，不混入日志控制码。完整语法、PATH 和纯终端运行说明见发布目录中的 CLI.md、COMMANDS.md。

本地修订同步固定随机队列与手动排序/重启恢复、v1/v2 平台搜索、歌单/M3U/撤销、歌词管理、24 小时图表和明细、显式批准的双向设备互听。配置由共享核心账户加密保存，托管扩展需明确授权，致命错误可能使宿主退出。图形窗口、主题、原生插件页面由桌面宿主提供；完整范围见 CLI_DESKTOP_PARITY.md。

开发构建：`dotnet build src/NonetMusicPlayerCli -c Release`。发布：`pwsh -File scripts/publish-cli.ps1`，生成三平台目录及 `publish/cli/archives` 纯净 ZIP，保留 Data 和旧目录。
