# 播放器命令参考

桌面终端与 CLI 输入未知命令时仅显示本地化“未知命令”，不写入异常日志，也不受最低显示日志等级过滤。无效参数、未闭合引号及实际执行故障仍按正常错误处理。两种宿主启用共享路由器的 `UnknownCommandsAsOutput`；命令确认与插件闸门不受影响。

桌面终端和独立 CLI 使用同一套公开语法：

```text
nonet <分类> <命令> [命令选项] [参数...]
nonet help
nonet help playlist add
nonet player play
nonet playlist create "日常"
nonet playlist delete <id> -y
```

分类和命令用空格分隔，不加 `--`，也不用点号。桌面终端及已启动的 CLI 会话可省略 `nonet`，例如 `player pause`、`help`；外部系统终端必须先调用 `nonet` 程序。内部操作 ID 和设置资源 ID 不属于输入语法。参数支持单、双引号，Windows 路径保留反斜杠。`--yes` / `-y` 明确确认，`--no` / `-n` 明确取消；`--` 后按字面参数处理。帮助仅显示当前宿主能执行的命令。

## 共享命令

### 设备互听

桌面和 CLI 都提供以下命令，使用各自独立的资料目录和共享会话。启动时不自动开放共享；`sharing on` 或主动连接时才监听。

```text
network status
network sharing on
network invitation
network connect "nonet://connect?..."
network requests
network accept <request-id>
network reject <request-id>
network peers
network playlists <peer-id>
network tracks <peer-id>
network play <peer-id> [playlist-id] [track-id]
network disconnect <peer-id|all>
network sharing off
network renew
settings set lanApprovalWaitSeconds 30
```

桌面的 `invitation` 复制本机邀请到剪贴板；CLI 返回本次邀请供用户复制，不写入磁盘日志。`connect` 的邀请参数不回显或保存到输入历史。邀请仅交给可信局域网中的自己的设备。`accept/reject` 只处理当前未过期请求，不能重复使用。连接主动开启本机共享以建立双向会话。`network play` 可直接播放整台设备或指定远端歌单；收藏与加入本地歌单使用查询返回的歌曲 ID。`renew` 轮换尚未使用的邀请，不解除已有连接。

下表每项都以 `nonet` 开头：

`network peers` 保留已配对但暂不可达的设备，并提供 `reachable` 布尔值及 `connectionState`（`available` / `reconnecting`）；暂时停网不撤销配对或移除歌单。主动 `network disconnect`、关闭共享和正常退出仍结束会话。

| 分类 | 命令与参数 |
| --- | --- |
| 无 | `help [category] [command]`、`clear`、`exit` |
| `app` | `exit` |
| `sleep` | `start <整数> [minutes或hours]`、`status`、`cancel` |
| `player` | `status`、`play [track-id或file]`、`pause`、`resume`、`stop`、`next`、`previous`、`seek <seconds>`、`volume <0-100>`、`mute`、`mode <repeat-all或repeat-one或shuffle>`、`devices`、`device <name>`、`gapless [on或off]` |
| `queue` | `list`、`play <playlist-id> [track-id]`、`select <track-id>`、`move <track-id> <1-based-position>` |
| `music` | `list [query]`、`info <track-id>`、`remove <track-id...>`、`search <query>`、`sources`、`query <global或local或source-id> <query>`、`results`、`more`、`undo` |
| `playlist` | `list`、`create <name>`、`rename <id> <name>`、`describe <id> <description>`、`delete <id>`、`add <id> <file或folder或track-id...>`、`remove <id> <track-id...>`、`move <id> <track-id> <position>`、`reorder <id> <position>`、`cover <id> <file或default>` |
| `favorite` | `add <track-id>`、`remove <track-id>` |
| `history` | `list`、`remove <track-id...>`、`clear` |
| `statistics` | `show [yyyy-MM-dd] [day或month或year]`、`hours [1-72]`、`history [session或interval或event或hour] [limit] [offset] [session-id]` |
| `settings` | `list`、`get <name>`、`set <name> <json-value>`、`reset` |
| `data` | `info`、`backup <file>`、`restore <file>`、`backup-directory <folder>` |
| `lyrics` | `show`、`import <file>`、`path`、`reload`、`export <file>`、`clear` |
| `plugins` | `list`、`install <impp-file或github-release-url>`、`enable <id>`、`disable <id>`、`uninstall <id> [keep-files或delete-files]`、`config <id> [json]`、`schema <id>`、`refresh <id>` |
| `plugins` 管理 | `info <id>`、`reload <id>`、`state <id>`、`invoke <id> <action> [json]`、`trust <id>`、`check-updates [id]`、`update <id>` |
| `playlist` 新增 | `tracks <id>`、`from-folders <folder...>`、`import <m3u-file> [playlist-id]`、`export <m3u-file> [playlist-id]` |
| 平台歌单 | `playlist follow <source-id> <catalog-id> [name]`、`playlist sync <playlist-id>`、`playlist unfollow <playlist-id>` |
| 跨来源搜索 | `music sources`、`music query global <关键词>`、`music results`、`music more`。将 `global` 换成 `local` 或音源 ID 可限定范围。 |
| 平台分享 | `music share <track-id>` |
| 软件更新 | `updates check`、`updates install`（需确认，选择当前宿主对应的版本与平台） |
| `album` / `artist` | `list`、`tracks <name>`、`cover <name> <file或auto或default>` |

无分类的命令操作终端本身。`nonet clear` 只清空显示和结果历史，保留磁盘日志、业务数据及方向键命令历史。`nonet exit` 在桌面版返回音乐主页，在 CLI 结束会话。`nonet app exit` 真正退出宿主进程。

位置从 1 开始。“我喜欢”ID 为 `liked`，不能删除或改名。歌曲、歌单 ID 从列表结果获取。文件 `nonet player play` 是临时播放；添加歌曲需指定歌单。系统默认输出设备标识为 `Playback.SystemDefault`。

`history remove` 只移除最近播放记录，不改变歌单。桌面歌曲浏览的 `music remove` 需要确认，会移除所有歌单引用及应用生成的数据，但不删除导入的源音乐或源歌词。专辑与艺术家只是分类，不提供删除歌曲功能。`plugins uninstall` 默认使用 `keep-files`，停用并解除安装记录，插件文件保留原位；`delete-files` 不可撤销地删除插件本体，仍需确认或 `-y`。

### 定时关闭与播放

- 在当前会话输入 `sleep start 30`，30 分钟后退出播放器。输入 `sleep start 2 hours` 可从现在起重新计时两小时。时长限整数分钟或小时，最短 1 分钟，最长 7 天。
- `sleep status` 返回是否启用、设定分钟数、剩余秒数和 UTC 截止时间。`sleep cancel` 取消当前倒计时。桌面播放器栏的「更多 → 定时关闭」使用同一个计时器。
- CLI 只控制当前进程。可在交互会话中设置，也可以用 `nonet --stay --command "player resume" --command "sleep start 30"` 恢复播放并等待倒计时结束。
- `player gapless` 查看无缝播放状态，`player gapless on` 开启，`player gapless off` 关闭。也可用 `settings set gaplessPlayback true`。两端分别记住选择。预读未完成或音频格式不匹配时使用普通切歌。
- `player pause` 和 `player resume` 自动使用短淡出和淡入。

### 全局搜索

`music query global "关键词"` 同时查找可见曲库、歌单、艺术家和已启用的搜索音源。返回的 `items` 可按 ID 播放或收藏。桌面端可用 `navigation open` 打开 `playlists` 中的 `page`，CLI 可用 `queue play` 播放结果中的歌单 ID。`artist tracks "艺术家名"` 列出对应作品。CLI 的 `failedSources` 列出本次未成功返回结果的音源。

`music more` 追加各来源的下一页，`music results` 查看当前结果。旧命令 `music search` 仍筛选曲库。CLI 的翻页和结果查询需要在同一会话执行。

## 桌面命令

`settings open` 打开设置目录并列出可用分组。`settings open playback` 直达播放与歌词，`settings back` 返回上一级。分组包括 `appearance`、`playback`、`general`、`network`、`terminal`、`data` 和 `about`，有可用插件设置时还会显示 `extensions`。

`settings accent` 查看取色方式和当前颜色。使用 `settings accent cover` 跟随封面，`settings accent background` 跟随背景图，或 `settings accent manual "#A895FF"` 设置固定色。三种方式互斥。通用入口 `settings set accentFromCover true` 和 `settings set accentFromBackground true` 同样有效。

| 分类 | 命令与参数 |
| --- | --- |
| `window` | `show`、`hide`、`minimize`、`maximize`、`restore`、`close`、`default-size` |
| `navigation` | `open <page>` |
| `settings` | `open [group]`、`back`、`accent [manual或cover或background] [#RRGGBB]` |
| `documentation` | `open` |
| `player` / `queue` | `player locate`、`queue show`、`queue hide`、`queue toggle` |
| `layout` | `reset`、`edit <true或false>`、`export <json-file>`、`apply <json-file>` |
| `desktop-lyrics` | `toggle`、`lock <true或false>` |
| `lyrics` | `open`、`close`、`toggle` |
| `music` | `details <track-id>`、`copy-link <track-id>` |
| `playlist` | `edit <playlist-id>` |
| `plugins` | `configure <id>` |
| `import` | `cancel` |
| `data` | `directory <folder>` |
| `selection` | `begin`、`end`、`all`、`clear`、`select <track-id...>`、`list` |

页面 ID 包括 `library`（音乐主页）、`songs`、`playlists`、`albums`、`artists`、`history`、`statistics`、`devices`（设备互听）、`plugins`、`terminal`、`settings`、`lyrics`。歌单使用 `playlist:<id>`，分类使用 `album:<name>` 和 `artist:<name>`。互听歌单使用 `playlist list` 返回的 `lan:<设备ID>:<歌单ID>` 查询。

`nonet statistics history` 分页读取长期听歌明细，缺省显示 100 个会话，每页最多 500 条；例如 `nonet statistics history event 50 0 <session-id>` 读取某个会话的播放事件。该命令不修改歌曲或历史记录。

`auto` 恢复解析封面，`default` 使用软件默认封面。`window close` 遵循托盘设置。裁剪等视觉编辑不模拟系统键鼠，命令操作其保存结果。

## 终端设置与日志

设置 → 终端包含独立不透明度、字体大小、历史行数和最低显示等级。历史默认 1000 行，范围 1–10000；字体 10–32 px；最低显示等级可选 INFO、WARN、ERROR。CLI 可使用：

```text
nonet settings set terminalScrollbackLines 2000
nonet settings set terminalMinimumLogLevel WARN
```

终端日志与 Logs 文件夹来自同一落盘记录流；命令输入只作终端回显，不记录为日志。等级筛选只影响显示，磁盘固定记录 INFO、WARN、ERROR。文件命名为 `yyyy-MM-dd_版本号.log`，同日同版本追加到同一文件；最多保留 10 个受管日期版本文件，单文件达 32 MiB 时保留约后 16 MiB 的完整行。原版本日志不被改名。

界面动作和终端操作共享业务状态和事务摘要。查询数据另行显示，Unicode 歌名直接输出文字。配置输入不回显、不加入输入历史，日志认证信息和路径脱敏。移除歌曲不会删除原音频；恢复和卸载等操作默认确认。仅安装可信插件，本终端不执行系统 Shell。
