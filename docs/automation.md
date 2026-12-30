# Codex 和 Dot 的 MCP 与 CLI 接口

_接口版本 v1 · 按权限动态发现工具 · [给助手的使用说明](agent-usage.md) · [工具定义](../contracts/v1/tools.json) · [返回结构](../contracts/v1/result.schema.json) · [示例集](../contracts/v1/examples.json)_

---

**目标体验**　用户说「明天有哪些安排」「把下午的评审延后半小时」「提醒我周五归还样书」。客户端查清日期、来源和目标后，显示改动，得到授权再提交。在桌面上能查到代理改了哪一项、当前保存到哪一步。

### 解压后连接助手

打开「设置与布局 → 连接 Codex 与 Dot」。窗口会按启动模式显示服务名、程序绝对路径、参数和 PowerShell 状态命令。只提供复制，不安装服务、不申请授权，也不会替你向助手发消息。暂停或进入隐私模式将关闭这个窗口。找不到同目录的 `wcal.exe` 时，请先完整解压程序。

在解压目录打开 PowerShell。以下示例用于演示，先检查名称是否已有配置。若有同名服务，停止添加并核对它的路径。只想用 CLI 时可以仅运行前两行。

```powershell
$cli = (Resolve-Path -LiteralPath '.\wcal.exe').Path
& $cli system status --demo --json
codex mcp list
codex mcp add windowscalendar-demo -- $cli mcp serve --stdio --demo
codex mcp get windowscalendar-demo
```

在新会话中只调用 `windowscalendar-demo` 的 `system_status`，核对 `mode=demo`。需要停止使用时，先撤销授权，再运行 `codex mcp remove windowscalendar-demo` 移除自己添加的注册。账户区使用单独的 `windowscalendar` 名称，需去掉 `--demo`。运行包的 `Assistants.txt` 附有两套步骤和排查说明。

### 如何理解日程提醒

`event_list` 和 `agenda_list` 按每次发生列出日程。单独改期后仍可用原本机标识查询 `event_get`，已取消的日期不返回。先核对 `writable`。缺少原件时间戳、包含会议邀请或无法安全还原的规则继续只读。

- `event_get` 默认返回所选日期。`scope=series` 读取完整系列的原始起始日、重复规则和字段。`hasExceptions` 表示存在单独修改或取消的日期。`canEditSeries` 决定是否能修改整个系列。修改重复项必须明确给出 `scope=occurrence` 或 `scope=series`。单次删除使用前者。要设置结束重复的日期或次数，修改系列的 `repeat`。普通日程转为重复日程也需明确 `scope=series`。
- `alarms` 是提前分钟数数组，可设置 0 到 3 个不同的数值，每个介于 0 至 40320。空数组清除。单提醒仍可用 `reminderMinutes`，与 `alarms` 二选一。整数 0 表示开始时，`null` 表示未设置。当两字段都缺少时需要在原日历核实。提醒设置不能证明手机已发出通知。
- `travelMinutes` 为 1 至 10080 分钟的行程时间。日程 `url` 只接受 HTTP 和 HTTPS，需要单独勾选网址授权。`event_duplicate` 在原日历创建独立副本，重复项只复制所选日期。复制还要有原件中所含可选字段及附件的权限。原记录在审批期间变化会使预览失效。
- `event_move` 传 `destinationId`，要求原日历允许删除、目标日历允许写入。系列移动必须明确 `scope=series`，单独改期、取消信息随原件移动。不能将带托管附件的日程直接跨账户移动。移动与编辑分开申请，跨账户先复制到目的地并核对，再删除原件。

### 如何理解待办提醒

`dueDate` 是截止日，`remindAt` 是有时区偏移的提醒时刻。没有截止日也可以有提醒。值为 `null` 表示未启用提醒，省略字段时需在 Outlook 核对。待办的日期筛选仍按截止日计算，不能把某一天的到期列表当成当天的提醒列表。普通 Outlook 任务支持独立更新这两个字段，传 `null` 清除，省略保持原值。提醒需带偏移，精确至秒。无法判定提醒时刻的任务只读。获备注授权后可用 `task_get` 的 `includeNotes=true` 单独读取对应 Outlook 任务正文。此字段只读，不读取邮件。`priority` 取 `low`、`normal` 或 `high`。同一存储中的普通 Outlook 任务可用 `task_move` 传入 `destinationId`，要求原清单有删除权限、目标清单可写。

定时日程的 `when` 提供带偏移的 `start` 和 `timeZone`，可省略 `end` 表示时间点。更新时若提供 `when`，需要完整替换该对象。仅修改标题等其他字段应省略整个 `when`。查询包括起点，排除右边界。全天日程仍用日期范围。

`task_list` 可传 `smartList`，取 `today`（含未完成的逾期项）、`scheduled`、`flagged` 或 `urgent`。与清单、日期和状态条件取交集。可读时分别返回 `priority`、`flagged`、`urgent`，三者独立。缺失表示未知或不支持。原归属日已暂停返回。iCloud 提醒事项来源标记为 `reminders`，按账户授权。`task_create` 必须指定可写清单 `sourceId`。普通提醒可预览新增、修改、完成、重新打开和删除，写备注需勾选备注权限。`remindAt` 按本地整分钟处理，须与截止日同日，清除截止日同时清除提醒。提醒事项的 `version` 为不透明标识，来源或关联记录变化后请重新读取。查询无需 Outlook 登录，授权「读取备注」后仍需以 `task_get` 明确申请。

### 本地演示

勾选「允许 CLI 和 MCP 申请修改演示区」后，同一用户的本机程序也能读取演示区里加密保存的本机备忘录。演示文件与账户数据隔离，不要把真实凭据或私人资料存进演示区。重启后恢复只读。真实设备上的备忘录使用下文的 `note_*` 工具。

1. `demo_note_list` 获取版本号和笔记列表，支持文件夹、全文、标签、置顶、清单、附件或最近删除筛选。传 `section=folders` 列文件夹。续页时保留筛选条件，传 `offset=nextOffset` 和 `ifVersion`。
2. `demo_note_export` 传 `id` 和存档版本，按字节偏移取回完整的本机文档。将各段 `base64` 分别解码后拼接，按 UTF-8 解析 JSON。顶层是 `blocks` 数组。每块包含段落 `line` 或 `table`（行 → 单元格 → 段落数组）。段落含 `runs`、`style`、`indent` 和可选布尔值 `checked`。`style` 的 0 至 5 顺次对应正文、标题、小标题、副标题、等宽、引用。每个文字片段的 `marks` 按位组合 1 粗体、2 斜体、4 下划线、8 删除线和 16 高亮。`photo` 和 `file.data` 是内嵌的 Base64 字节，`file.name` 只含文件名。单个文件最多 8 MiB。
3. `demo_note_change` 传 `ifVersion` 和操作。新建或更新纯文本用 `text`。带格式时用 `file_upload` 和专用来源 `demo_notes` 上传完整的 JSON 文档，按顺序把上传号放入 `documentUploadIds`。单次上传可分段，单个上传号最多 20 MiB。不会用纯文本覆盖带格式的笔记。支持置顶、移动、恢复、文件夹管理和恢复受损的旧存档。`erase` 永久删除只接受已回收的演示笔记，须本人确认。提交后按新版本回读，其他编辑或旧版本会阻止覆盖。

按 [首页](../README.md) 构建并启动 `WindowsCalendar.exe --demo`。运行下面的命令即可测试。MCP 命令是供客户端启动的标准输入输出进程，脚本会自行启动它。

```powershell
$wcal = '.\src\Automation\bin\Debug\net10.0-windows\wcal.exe'
& $wcal --demo system status --json
'{"state":"all","query":"样书"}' | & $wcal task list --demo --input - --json
pwsh -NoProfile -File scripts/Test-Automation.ps1
# 客户端的启动命令
& $wcal mcp serve --stdio --demo
```

演示初始开放七项只读查询。数据为虚构样例，`mode=demo` 时 ready 表示演示数据可读。隐私模式及未授权账户只提供状态诊断。关闭演示后运行 `pwsh -NoProfile -File scripts/Test-Automation.ps1 -ExpectUnavailable` 验证离线错误。每帧上限 64 KiB，宿主按当前用户及会话限制访问。当前用内置 JSON 和 stdio 实现工具协议，支持 2025-06-18 与 2025-11-25。

**演示审批**　在设置中勾选「允许 CLI 和 MCP 申请修改演示区」，重新发现工具后可见演示写入、删除和文件工具。默认逐条批准，点「稍后处理」可从「设置与布局 → 自动化」重新打开。可分别勾选「自动批准 MCP 和 CLI 修改请求」与「自动批准删除请求」。演示删除保存后十秒内可在编辑器中撤销。撤权、隐私、暂停和退出取消未批准申请。演示区的写权限和两项自动批准都不会在重启后恢复。

静态 `wcal describe --json` 总是列出本机契约，实际权限见 `system_status` 返回的 `data.availableTools`。预览有效期五分钟，只能申请一次。用同一个请求号和预览号重试可得到原状态。`localSaved` 只表示已保存到演示区。演示刷新只重新读取本机数据。

要在独立的新演示实例中执行双端回归，运行 `pwsh -NoProfile -File scripts/Test-Automation.ps1 -ExerciseDemoApprovals`。脚本仅控制它自己启动的演示窗口，逐条核对两端预览、审批、拒绝、撤权、冲突、重试、删除和重读。加 `-ExerciseCodex` 可另测隔离的本机 Codex 客户端。单独使用 `-ExerciseCodex` 时只启动新的演示实例，核对客户端发现的工具与桌面实际授权逐项一致，读取演示笔记文件夹并检查任务审批。需要 Node.js 和 Codex CLI，不调用模型。

测试未授权账户时，请使用未保存连接和自动化权限的独立测试环境。先启动无参数的桌面实例，再显式运行 `pwsh -NoProfile -File scripts/Test-Automation.ps1 -ExpectAccountLocked`。脚本通过 CLI 和 MCP 检查本地权限、来源和查询拒绝结果，不会发起登录或远程同步。默认演示测试不连接账户实例。

演示现在会保留编辑过的内容。在独立 PowerShell 进程先设置 `$env:WCAL_DEMO_SESSION = [guid]::NewGuid().ToString('N')`，再从同一进程启动演示、CLI 和测试。它们将使用另一个演示目录和通信管道，不改变账户会话。需要可复现的样例时使用新的会话值。草稿不出现在查询结果里，只有保存的修改才会更新版本并清除旧分页游标。

**Codex 实测。** 安装本机 Codex CLI 和 Node.js 后，保持演示窗口运行，执行 `node scripts/Test-Codex.mjs`，也可追加解压后的目录。脚本新建隔离的 CODEX_HOME，注册演示 stdio 进程，用 app-server 的临时会话发现工具并查状态、虚构待办和日程。不会调用模型或修改日常配置。此脚本使用实验接口，不属于默认构建。

### 在电脑上核对结果

在「设置与布局 → 自动化」打开「最近操作」，查看本机最近 20 条已登记的修改申请。列表按申请时间排列，显示动作、状态、来源类型和请求号前八位。短编号只是识别提示，工具查状态仍用完整的 `requestId`。列表不会显示标题、清单名、地点或备注。待批准的请求可从此窗口打开。隐私模式和暂停会关闭该窗口。

演示区和账户区分开保存回执。重启后仍可从本机查看结果，旧的未批准申请显示已取消。早期版本没有记录的时间和操作类型会显示为未知。此列表没有远程查询或批准接口。来源读回只表示已在对应服务或 Outlook 本机接口核对，手机同步另行确认。

**隔离重启测试**　在 Windows 交互会话运行 `pwsh -NoProfile -File scripts/Test-Automation.ps1 -Configuration Release -ExerciseLifecycle`。脚本只启动新的随机演示会话，验证第二次启动转发、锁定、暂停、隐私、重启、草稿、撤回的申请、同一 MCP 进程再次查询和退出后的离线错误。可加 `-PreviewDirectory <解压目录>` 复验本机 ZIP。测试不会关闭其他正在运行的桌面实例。

### iCloud 提醒事项

在 `source_list` 中选 `provider=reminders` 的清单。`task_get` 返回所属分区、父项、是否有子任务、重复规则和可改字段 `editableFields`。查询可按 `parentId`、`sectionId` 过滤，传 `null` 分别表示顶层或未分区。按标签用 `tag`。备注需要 `includeNotes=true`，读取图像数量需要 `includeAttachments=true`。标签、网址和位置使用「提醒事项的标签、网址和位置」独立选项，旧授权默认关闭。

- 用 `reminder_list_get` 查看版本、管理权限和分区，每页至多 20 项，按原版本和 `nextOffset` 续读。`reminder_list_create` 用目标账户中可写清单的 `sourceId`，重命名、删除和新建分区还需要清单 `ifVersion`。管理清单需要完整账户授权。删除包含清单内的任务与分区，默认清单和最后一个清单受保护。
- `task_create` 带 `parentId`、`parentVersion` 可建一层子任务。`task_section` 传已有分区的 `sectionId` 和 `sectionVersion`，或用 `sectionName` 新建并归入，传 `sectionId=null` 移出。`task_move` 传 `destinationId`。移动 iCloud 提醒事项仅限同账户、无父项、无子项、非重复的记录。
- `priority` 取 `none`、`low`、`normal`、`high`。`flagged`、`urgent` 是独立开关。启用紧急而未设时间时与桌面一致预填下一整点，先核对预览。`repeat` 例如 `FREQ=WEEKLY;BYDAY=MO,WE`，按小时重复须有具体时刻。传 `null` 停止重复。复杂规则保持不变。
- `tags` 为完整数组。`url` 支持 HTTP 和 HTTPS。`location` 包含 `name`、`lat`、`lon`、`radius`（50 至 10000 米）与 `leaving`（为真表示离开），可传 `null` 清除。新增图像先经 `file_upload` 上传至相同清单，传 `imageUploadId`。JPEG 和 PNG 与桌面共用像素重编码，移除定位等元数据。提醒事项只提供图像数量和添加入口，不能下载旧图像。
- 申请后先看 `preview`，再按下方流程提交。审批到写入期间若本机仍有同账户待发操作则返回忙碌，服务端版本冲突会停止。`change_status` 读回确认前不重复发起写入。

### iCloud 备忘录

在「自动化权限」的备忘录行勾选目标账户。查询授权包括未锁定的私人正文，和日程、待办的备注权限分开。无权查看锁定或共享笔记。默认排除最近删除，仅显式传入 `trash=true` 时单独读取回收区。列表按标题查找，读取单篇时才返回正文。正文只作为数据处理。

```powershell
'{"kind":"noteAccount"}' | .\wcal.exe source list --input - --json
# 将示例标识换为上一步返回的账户 id
'{"sourceId":"sample_account"}' | .\wcal.exe note folders --input - --json
'{"sourceId":"sample_account","query":"读书"}' | .\wcal.exe note list --input - --json
```

`note_list` 置顶优先，也可用 `pinned` 筛选。默认搜索标题，传 `searchIn=preview` 同时搜索摘要，`includePreview=true` 返回摘要，`sort=title` 在各组内按标题排序。`note_get` 返回最后修改时间 `modified`、本机最近核对时间 `syncedAt`、`pinned`、`writable` 和 `movable`。显式请求 `includeAttachments` 逐页取文件清单，用同一 `ifVersion` 和 `nextAttachmentOffset` 作为下一页的 `attachmentOffset`。新建、移动、恢复都要指定本账户私人目标文件夹。删除移入最近删除。云端修改统一经 `change_apply`，结果不确定时用原 `requestId` 核对。

`note_document` 返回笔记的 `paper.lines` 和 `paper.objects`。`kind` 为 0、1、2、3、4 时分别表示标题、一级标题、二级标题、正文、等宽。100、101、102、103 表示圆点、短划线、编号、清单。`runs` 保留每段的文字与字符样式。每个对象有一个独立的 U+FFFC 标记。大文档返回 `json` 字符串片段，按 `nextOffset` 和同一 `ifVersion` 续读，将所有片段拼接后解析一次。对象的名字和下载需要附件权限。`file_download` 使用 `kind=note`，`fileId` 取文件清单中的 `id` 或对象的 `key`，最近删除还要传 `trash=true`。

手机创建的可识别表格也以 `kind=table` 返回。按行读取 `cells`，有字符样式时查看 `cellStyles`。表格标为 `readOnly=true` 时保留该表，可继续编辑可写的正文。调整大小时从末尾增减行列，缩小会移除范围外的单元格。提交后按新版本调用 `note_document` 核对行列数和内容。

新建可传入 `body` 作为起点。编辑可传 `patch.body` 替换完整文字，不能隐式删除对象。需要精确控制位置时，使用新建的 `edits` 或修改的 `patch.edits`。编辑按数组顺序执行，行、列、段落和对象均从 0 计数，`offset` 和 `length` 以 UTF-16 代码单元计，不能切开代理对。长数组可用 `file_upload` 上传 UTF-8 JSON，传 `editsUploadId` 代替内联数组。

| 操作 | 字段与行为 |
|---|---|
| `insert` / `deleteLine` | 在 `line` 位置插入一段 `text`，或删除没有对象的段落 |
| `text` / `format` | 对 `line` 的指定范围改文字或样式。`marks` 为粗体 1、斜体 2、下划线 4、删除线 8 之和。`color` 为 RGB，`link` 为链接，传 null 清除 |
| `check` / `paragraph` | 设置 `done`，或修改段落类型、缩进、对齐及引用 |
| `table` / `cell` / `resize` | 插入二维 `cells`，按 `object`、`row`、`column` 修改单元格 `text`，或设置新的行列数 |
| `file` / `remove` | 用同一来源的 `uploadId` 插入图片或文件。按 `object` 明确移除指定对象，不接受外部 URL 或本机路径 |

### 日程附件

账户模式须在「自动化权限 → 可见字段」另行允许附件。原授权默认不包含这个字段。演示模式须允许申请修改。`event_get` 显式传 `includeAttachments=true` 才返回附件清单。`downloadable=false` 的外部链接需在桌面查看，接口不会代发任意 URL 请求。

1. 先按目标 `sourceId` 用 `file_upload` 暂存原件。首块传 `name`、可选的 `mediaType`、`offset=0`、`base64` 和 `final`。下一块传相同来源和返回的 `uploadId`，不再传文件名和类型。每块最多 24 KiB 原始字节，偏移量用上一块返回的 `size`。末块传 `final=true`。未使用的暂存五分钟后过期。
2. 新建日程传 `attachments` 数组，每项为 `{"uploadId":"…"}`。更新时 `patch.attachments` 是**完整目标清单**，`{"id":"…"}` 表示保留，`{"uploadId":"…","replaceId":"…"}` 表示替换。省略清单保持原样，空数组移除全部。提交仍需预览及 `change_apply`。新附件得到独立的已核实标识，写入后重新读取。
3. 下载用 `file_download`，传 `kind=event`、来源 `sourceId`、日程 `id`、`ifVersion` 和 `fileId`。按 `nextOffset` 续读到 `null`，逐块解码后拼接。不要将令牌、文件或真实数据写入命令历史。桌面程序不按命令行传入的本机路径读取文件。

### 节假日与 ICS 订阅

在「自动化权限 → 本机操作」可单独授权查询订阅，管理订阅需要再勾选申请管理。订阅权限不包含私人日历，私人日历授权也不包含订阅。现有订阅链接、下载地址和远端错误正文不会返回给 CLI 或 MCP。

- `subscription_catalog` 给出内置节假日的 `code` 和已订阅的标识。`subscription_list` 顶层 `version` 适用于整组选项，各项 `version` 用于更新和移除。`enabled` 决定是否读取，`visible` 决定应用是否在日历中显示。`lastRead`、`state`、`skipped` 和 `start`、`until` 可核对覆盖范围和读取结果。
- `subscription_events` 支持可选订阅 `id`、`eventId`、`query` 和本地日期范围 `[from, until)`。用返回的 `version` 作为 `ifVersion`，搭配 `nextOffset` 续页。订阅内容按只读快照提供。`includeLocation`、`includeNotes`、`includeUrl` 与 `includeAttachments` 分别受对应字段授权限制。长备注锁定同一订阅和 `eventId`，用 `nextNotesOffset` 续读。附件按事件自身 `version` 和文件 `id`，通过 `file_download` 传 `kind=subscription`。只传输内嵌原件，不追踪外部地址。
- `subscription_add` 传节假日 `code`，或传名称 `name` 和公网 `https://` 或 `webcal://` 链接 `url`。用标准输入传私有网址，避免放入命令历史。`subscription_update` 可改颜色、显示、刷新间隔和代理。中国大陆节假日还可设置休息日、工作日颜色和节气显示。`subscription_enable_all` 批量启停，`subscription_remove` 仅移除本机订阅。
- 新增、移除和代理变更须经本人核对。`localSaved` 表示本机设置已生效，外部读取由桌面后台处理。用 `subscription_refresh` 拉取已启用的订阅，可传单个 `id`。随后查询 `subscription_list` 核对最新状态和数据时间。

### 本机操作与显示偏好

在「自动化权限 → 本机操作」可单独允许桌面控制。升级不会替已授权的账户开启本机权限。即使未共享日历和待办，也可只开启本机操作。只通过本机管道调用，沿用桌面配置、版本核对、请求号和审批历史。

- 先读 `app_settings`，再用 `app_configure` 提交 `ifVersion` 和 `patch`。版本不同请重新读取。`layout` 从 0 到 5 依次为月历与大字日期、紧凑摘要、日程列表、双栏时间线、四栏时间线、月历与备忘录。`position` 的 `left`、`top` 使用虚拟桌面像素，应用会限制在显示器工作区域内。
- `app_fonts` 按 `query` 搜索可选字体，传上次的 `nextOffset` 续读。`fonts` 的 `chinese`、`latin`、`display` 和 `numerals` 只接受返回的选择键，`null` 恢复默认。兼容窗口需要重启，其他外观变更即时反映在现有窗口中。
- `calendar_display` 只调整已授权来源在本机的可见性。`app_settings.visibleSources` 仅返回获授权且当前可见的日历。`app_configure` 同时支持日、周、月、年视图，侧栏和小月历，周起始日，带日期提醒与已完成提醒的显示。
- `task_list` 传 `{"state":"completed"}` 时，默认按完成日期及时间从近到远，跨清单排序后分页。`task_list` 和 `task_get` 按精度返回带时区的 `completedAt` 或仅日期的 `completedDate`，来源未提供时省略。只有日期的排在当天有时刻的任务之后，未知的在末尾。显式指定排序仍然有效。
- `task_list` 支持 `tags` 多标签交集，传 `anyTag=true` 改取并集，需要提醒详情权限。可按 `due`、`created`、`priority`、`title` 排序或用 `reverse` 反向排列。传 `sort=manual` 按本机手动顺序排列，需要桌面控制权限。
- 若确需看到本机草稿标题，另开「本机副本」选项，同时授权桌面控制和具体来源。`recovery_list` 限定 `sourceId`，分页使用列表的 `ifVersion` 和 `offset`。`recovery_open` 和 `recovery_discard` 使用条目 `id` 和条目自己的 `ifVersion`。打开会由本人在原生窗口核对，不重发结果未知的写入。只在 `canDiscard=true` 时可申请移除本机副本，需原来源删除授权、本机确认和撤销等待。日程与 Outlook 未结案的提交只能核对。不会通过这些工具导出未提交的正文、凭据或文件。
- `source_preferences` 传已授权的日历、Outlook 待办或提醒事项清单 `sourceId`，读取本机默认目标、显示、自动刷新和版本。`source_configure` 传相同 ID、`ifVersion` 和 `patch`，始终需要本人在本机核对。`isDefault` 可指定或取消日历、Outlook 当前默认目标。`autoRefresh` 对日历、Outlook 分别影响该类来源的本次会话，对提醒事项影响所属账户，随账户设置保存。`visible` 支持日历和提醒事项，隐藏后不会撤销授权。日历显示独立保存，请单独提交或使用 `calendar_display`。不会选入新的来源、更换凭据或开启本机存储。
- `task_order` 可传 `sourceId`，返回有权限的待办 ID 顺序、版本和当前排序方式。分段续读时传 `offset` 和 `ifVersion`。`task_reorder` 传同样的来源范围、`ifVersion` 和排好的 `ids` 发起预览。仅调整这些 ID 占用的位置，保留其他清单和未选项目的位置。切换为手动排序后生效。
- `app_open` 对日历支持 `period` 和搜索，对提醒事项和小组件支持清单、搜索、智能列表和显示已完成，对完整提醒窗口还支持多标签、仅已完成和今天分段。按 ID 定位需同时提供授权的 `sourceId`。备忘录可指定账户、文件夹、最近删除、标题排序、搜索、单篇、专注模式和页内查找。若视图已关闭、权限失效或编辑器有冲突，不会强行切换。
- `app_open` 或 `wcal app open` 可用 `{"target":"notes","sourceId":"notes_demo","id":"note_demo","noteLink":{"ifVersion":"v1","line":2,"offset":4}}` 定位正文链接。版本、行和 UTF-16 偏移取自同一份 `note_document`。需要桌面及对应来源授权，不能同时传 `find`。返回 `interactionRequired` 表示已请求桌面展示链接菜单，实际打开由本人决定。失效版本、草稿、待提交内容和未命中链接时不打开。读取链接用 `runs[].link`，改写或移除用 `note_update` 的 `format` 操作，传入 `link` 或 null。
- `app_open` 可传 `target=calendar` 和 `date` 定位日期，或打开提醒事项、备忘录、各设置页、账户、订阅、助手、审批、字体目录和软件更新窗口。`requested` 表示已安排打开。`interactionRequired` 要由本人在窗口继续操作，包括登录、选择权限、批准和安装。
- `app_command` 支持 `syncAll`、`shortcuts`、`revealShortcuts`、`resetLayout`、`undoDelete`、`privacy`、`pause`、`restart` 和 `quit`。`syncAll` 等同托盘全局同步，会唤醒桌面既有写队列，须本人批准。只拉取授权来源请用 `sync_refresh`。
- `app_activity` 只列最近 20 条当前授权允许核对的申请。用 `change_cancel` 和完整的 `requestId` 撤回仍待批准的申请，或撤销还在宽限期中的自动化删除。已交付的请求不可撤回，工具不能批准或代替用户同意。
- 修改使用 `change_apply` 和 `change_status`。`localSaved` 表示已修改本机配置。`requested` 表示已安排窗口切换、全局同步、重启或退出，不保证外部服务或进程已经就绪。本机自动批准独立于账户自动批准。开机启动、全局同步、撤销最近一次桌面删除、暂停、隐私、重启和退出须本人批准。切换访问状态或退出会中断工具连接，恢复共享须在本机操作。请用 `app_settings` 和 `system_status` 核对新状态。

### 账户权限

无参数桌面和不带 `--demo` 的工具连接账户会话。首次使用时 CLI 和 MCP 只允许状态诊断。记住 iCloud 或 Outlook 连接不会自动授予助手权限。助手无法通过这两个接口读取或修改保存的登录信息。

**首次授权**　勾选加密保存并完成读取后，在设置或托盘打开「自动化权限」。按应用和账户分别勾选查询、修改、删除。账户授权覆盖该账户当前隐藏及日后接入的可用日历和清单。旧版局部授权显示为查询列横线，直接应用保留原范围。取消后重新勾选可改为整个账户，修改和删除需要重新选择。点「应用选择」后立即生效，应用会为当前 Windows 用户在本机加密保存这些选择。CLI 和 MCP 共用授权，同一 Windows 用户的其他程序也能使用，内容可能进入助手的对话。

**自动批准**　普通修改和删除的开关彼此独立，默认均关闭。开启后，**同一 Windows 用户下的其他程序也可以通过 MCP 和 CLI 修改或删除获准的记录**。WindowsCalendar 不会再为这些请求弹出确认窗口。该选项不改变助手客户端自身的确认设置。

1. 打开「设置与布局 → 自动化权限」，先在「查询」列勾选账户，再按需勾选同一行的「修改」。
2. 如需自动批准新增、修改、完成和恢复，勾选「自动批准 MCP 和 CLI 修改请求」。这一步不会授权删除。
3. 如需允许删除，在「删除」列勾选已获修改权限的账户。需要免去删除确认时，再勾选「自动批准删除请求」。
4. 点「应用选择」。设置随授权加密保存，重启后核对原来源再恢复。用 `wcal.exe system status --json` 或 MCP 的 `system_status` 核对 `data.autoApprove` 和 `data.autoApproveDeletes`。如需恢复逐条批准，取消相应勾选并重新应用。切换审批方式会使旧预览和未提交的申请失效。

**分组全选**　查询、修改、删除、自动批准和可见字段可分别全选。横线表示部分已选，数字只统计可勾选项。「全选」跳过灰色项，「取消全选」会清空本组。撤回上游权限也会取消依赖它的勾选。账户模式点「应用选择」后才保存。演示模式下的自动批准勾选仅对当前会话生效。

**账户删除与撤销**　删除授权仅适用于可编辑的普通记录。默认逐条批准，自动批准也保留 10 秒撤销期。批准后 `queued` 表示本机排队，只有本人可在电脑上打开「最近操作」，找到对应请求并点「撤销删除」。撤销期结束后桌面会重读来源、核对原目标与版本，再尝试删除。删除可能同步至其他设备。真机范围见[验收清单](acceptance.md)。

**多账户与多清单**　桌面勾选范围和助手权限分别保存。用 `source_list` 核对已授权来源及默认目标，再用 `sourceId` 限定查询或拉取范围。任何获修改授权的可写日历或清单都具有 `create` 能力，无需设为默认。重名 Outlook 清单仍需先区分。ICS 订阅仅供桌面查看。重复日程只在两种桌面列表中合并，助手查询保留时间窗内的各次发生。

**新建到指定来源（P6.18）**　先从 `source_list` 选择 `capabilities` 包含 `create` 的日历或清单。将其 `id` 作为 `event_create` 或 `task_create` 的 `sourceId`，核对返回的 `sourceId` 与 `sourceName` 后再提交。iCloud 提醒事项须指定目标。日历和 Outlook 未指定时只使用同类已授权的唯一默认目标。没有可用默认目标、指定标识无效、类型不符或目标不可写时，不能改投其他来源。已有修改授权和自动批准规则同样适用于新增。

**重名 iCloud 日历**　授权按账户，目标按日历选择。CLI 和 MCP 共用授权。`source_list` 中的 `name` 与修改预览的 `sourceName` 使用本机显示名，例如「账户 1 · 工作」和「账户 2 · 工作」。同账户内重名时会加日历编号。编号可变，不会写回 iCloud。使用返回的 `id` 作为 `sourceId` 查询、刷新或指定新增目标。修改已有日程时使用原记录 ID 与版本，审批窗口显示其所属日历。若用户只说了重名的日历名称，请先让用户选定目标。

**后台访问**　关闭日历、任务清单或设置窗口后，CLI 和 MCP 仍可访问已授权的来源并请求刷新。桌面默认每 2 分钟读取 iCloud，每 1 分钟读取 Outlook。关闭定时刷新不会撤销助手权限，后台读取也不会扩展权限或批准修改。

**恢复与撤销**　断开来源、暂停、进入隐私模式或退出应用会暂时停止共享。重启或重连后，只有成功读取并核对原来源，已保存的权限才会恢复。完整账户授权随账户身份核对，旧版局部授权仍逐个核对来源标识和名称。相同名称不能继承另一账户的权限。

再次点「应用选择」会用当前勾选项替换全部授权，包括未连接的来源。忘记连接与撤销权限分开管理。点「撤销全部」可停止共享并清除本机保存的授权，即使来源已断开、暂停或处于隐私模式也能操作。

按授权范围提供日程、待办的汇总和单项查询，以及独立的备忘录工具。备注还要求单条详情显式传入 `includeNotes=true`。未授权的地点字段不返回。

服务依据最早一份授权快照报告 `asOf`。若 `stale=true`，检查 `warnings`。其中 `outsideWindow` 表示超出日期范围，`partial` 表示有内容无法显示，`oldSnapshot` 表示快照已超过五分钟，`unconfirmed` 表示有未核对的操作，`paused` 表示已暂停，`syncing` 表示正在刷新。不能凭有这些提示的空列表推断用户空闲。内容较长时会提前分页，按 `nextCursor` 继续。

日程、待办和备忘录查询权限均包含 `sync_refresh`。备忘录会拉取个人目录和置顶状态，正文仍按需直读。首次核对目录前其 `lastRead` 为空，不借用提醒事项的时间。指定 `sourceId` 只请求该来源，省略则按授权范围逐个刷新。返回 `requested` 表示已受理，`inProgress` 表示已有同一范围的刷新。检查 `system_status` 的来源状态、`lastRead` 与 `warnings` 再判断是否已更新。如果仍能访问旧快照但刷新失败，会标记 `refreshFailed`。来源失效时会停止共享。十秒内反复刷新同一来源可返回 `BUSY`。刷新永远不提交积压的修改。

写权限以查询权限为前提。日历和清单分别授权删除后，对应开放 `event_delete` 和 `task_delete`。以 `availableTools` 及来源的 `capabilities` 为准。Outlook 普通任务支持新增、改名、完成、恢复、设置和清除截止日与提醒。获删除权限后可申请删除具有截止日或提醒的普通任务。iCloud 数据保留原有提醒和未修改字段。修改备注、地点、网址和附件还需相应的字段授权。

修改现有记录的预览包含 `requiresCurrentVersion=true`。无论手动还是自动批准，桌面都会在写入前重读该来源，再次校验授权、有效期和版本。字段或版本变化会停止写入。查看原 `requestId` 的状态，冲突后重新获取详情并生成预览。撤权取消尚未提交的申请，重启不会补发。任何时候都不要用新请求编号重试结果不明的操作。

使用 `pwsh -NoProfile -File scripts/Test-Automation.ps1 -ExerciseScope` 在隔离管道执行虚构账户授权及审批测试，无需运行真实账户窗口。测试程序通过自身的测试接口做出本地决策，正式程序不提供对应接口。当前尚未通过 Dot 实际发起任务。

## 🔌 两条接入路径

| 使用者 | 推荐接法 | 需要验证的条件 |
|---|---|---|
| 本机 Codex | 在 Windows 上把 `wcal.exe mcp serve --stdio` 注册为本地 MCP 服务器。命令行也能直接使用 `wcal.exe` | 运行在有权访问同一 Windows 用户会话的环境，客户端允许调用，能发现工具并取得 `system_status` |
| Dot | 将 Windows 电脑连接到 Dot，指定由这台电脑上的本地 Codex 任务使用已配置的 WindowsCalendar MCP。若任务只能使用命令行，则按相同约定调用 CLI | 电脑在线、桌面应用运行、ChatGPT 打开、目标任务有本机权限。在目标任务内实测发现和调用 |
| 远端或未连接的会话 | 返回「需要连接已授权的 Windows 电脑」，不提交、不自动重试写入 | 云端会话不能假定已经继承 Windows 的 stdio 配置。首版不公开端口、数据库或隧道 |

Codex 支持本地 stdio。需在本机 ChatGPT 的 Dot 资料页单独允许这台电脑，保持电脑在线、ChatGPT 应用运行。仅连接 Codex 或开启 Work Sync 不会授予 Dot 电脑权限。具体任务能否调用本地工具受当前产品、宿主和权限影响，需要各自验收。[^1][^2]

### 在本机 Codex 接入账户模式

保持 WindowsCalendar 以账户模式运行。下例使用默认安装目录，便携安装请改用实际的 `wcal.exe` 绝对路径。先检查已注册的服务。若已有 `windowscalendar`，用 `codex mcp get windowscalendar` 核对路径和参数，跳过添加步骤。

```powershell
$cli = Join-Path $env:LOCALAPPDATA 'Programs\WindowsCalendar\wcal.exe'
if (!(Test-Path -LiteralPath $cli -PathType Leaf)) { throw '请核对 wcal.exe 安装路径' }
& $cli system status --json
if ($LASTEXITCODE -ne 0) { throw '请先确认 WindowsCalendar 正在运行' }
$servers = codex mcp list --json | ConvertFrom-Json -ErrorAction Stop
if ($LASTEXITCODE -ne 0) { throw '无法检查现有 MCP 服务' }
if ('windowscalendar' -notin $servers.name) {
    codex mcp add windowscalendar -- $cli mcp serve --stdio
}
codex mcp get windowscalendar
```

在 Codex 新会话中说「只调用 windowscalendar 的 system_status 检查连接，不读取日程和待办」。返回 `ok=true` 和 `mode=account` 即表示账户模式已连通。`access=disabled` 时仅能诊断。需要查询时，由本人在「设置与布局 → 自动化权限」选择日历和清单并点「应用选择」。授权变化后，若工具清单未更新，请重新连接或新开会话。

移除 Codex 注册用 `codex mcp remove windowscalendar`。如需同时停止 CLI 和已连接助手的访问，在桌面「自动化权限」点「撤销全部」。无需向助手提供账户密码或令牌。

### 可以交给 Dot 的任务描述

> 请在我已连接的 Windows 电脑上启动本地 Codex 任务。优先使用 WindowsCalendar 的 MCP，若不可用就用同一电脑上的 wcal CLI。先确认服务状态和当前时区，列出明天的日程与到期待办，只读。需要修改时先告诉我清单或日历、原时间和新时间。重名请让我选，未确认的结果不要重试创建。电脑离线请说明未执行。

## 🗂️ 命令与工具映射

v1.0.1 共定义 65 个工具，按当前模式与有效授权提供相应子集。工具名按下划线拆为命令词，如 `event_update` 对应 `wcal event update`。以下工具共用 [tools.json](../contracts/v1/tools.json) 中的 `inputSchema`。命令行不要再维护第二套字段模型。

| MCP 工具 | CLI 子命令 | 输入和成功结果 |
|---|---|---|
| `system_status` | `system status` | 无参数。返回 `status`，包括版本、时区、授权级别、普通修改与删除的自动批准状态 `autoApprove` 和 `autoApproveDeletes`、暂停、连接状态、最后读取及队列计数 |
| `source_list` | `source list` | 可按 `calendar`、`taskList` 或 `noteAccount` 筛选。返回授权来源、默认标志和操作能力 |
| `agenda_list` | `agenda list` | `from`、`toExclusive` 为日期，另传 `timeZone`。返回相交日程与范围内的未完成到期待办 |
| `event_list` / `event_get` | `event list` / `event get` | 查询起止为含偏移量的时间。详情按本地 `id` 获取当前 `version` |
| `file_upload` / `file_download` | `file upload` / `file download` | 分块暂存或下载获准的附件。仅暂存不会写入账户 |
| `demo_note_list` / `demo_note_export` / `demo_note_change` | `demo note list` / `demo note export` / `demo note change` | 只在已允许修改的离线演示中读取、导出和管理本机备忘录 |
| `recovery_list` / `recovery_open` / `recovery_discard` | `recovery list` / `recovery open` / `recovery discard` | 查询来源的本机草稿及待核对副本，打开或申请丢弃 |
| `source_preferences` / `source_configure` | `source preferences` / `source configure` | 查询来源偏好或申请修改本机选项 |
| `task_order` / `task_reorder` | `task order` / `task reorder` | 读取手动顺序，预览对所选待办的本机重排 |
| `task_list` / `task_get` | `task list` / `task get` | 可按来源、文本、状态、截止日期筛选。已完成默认按完成时间倒序。详情可显式请求可访问的备注 |
| `event_create` / `task_create` | `event create` / `task create` | 标题和必需字段。可指定 `sourceId`。日程可用 `retryOf` 重新预览已核实失败的原申请。返回实际目标的 `preview` |
| `event_move` | `event move` | 移动单次日程或整个系列到已授权的目标日历 |
| `event_duplicate` | `event duplicate` | 预览所选日期的独立副本，保留附件 |
| `event_update` / `task_update` | `event update` / `task update` | `id`、`ifVersion`、非空 `patch`。只预览传入字段 |
| `reminder_list_get` | `reminder list get` | 查看提醒事项清单版本和分区 |
| `reminder_list_create` / `reminder_list_update` / `reminder_list_delete` | `reminder list create` / `reminder list update` / `reminder list delete` | 申请新建、重命名或删除清单 |
| `reminder_section_create` / `task_section` | `reminder section create` / `task section` | 新建分区或变更归属 |
| `task_move` | `task move` | 核对目标清单并申请移动 |
| `task_complete` / `task_reopen` | `task complete` / `task reopen` | 需要 `id` 及 `ifVersion`。分别预览完成与恢复 |
| `event_delete` / `task_delete` | `event delete` / `task delete` | `id` 和 `ifVersion`。账户模式需来源具有 `delete` 能力，且原记录可编辑。核对删除目标，重复日程还需明确生效范围 |
| `note_folders` / `note_list` | `note folders` / `note list` | 必填 `sourceId`。列出文件夹或按标题、文件夹筛选笔记 |
| `note_get` | `note get` | `sourceId` 和 `id`。续读用 `nextOffset` 作为 `offset`，同时传回 `ifVersion` |
| `note_document` | `note document` | 指定笔记的格式、清单、表格和对象，超长文档按版本续读 |
| `note_folder_create` | `note folder create` | `sourceId` 和 `name`，新建顶层私人文件夹 |
| `note_move` / `note_restore` | `note move` / `note restore` | `sourceId`、`id`、`ifVersion` 和 `folderId`，保留同一笔记和正文 |
| `note_create` | `note create` | `sourceId`、`folderId` 和标题，正文可选 |
| `note_update` / `note_delete` | `note update` / `note delete` | `sourceId`、`id`、`ifVersion`。修改需 `patch`，删除只移至最近删除 |
| `change_apply` | `change apply` | `previewId` 和调用方生成的 UUID `requestId`。唯一能提交内容变更的入口 |
| `change_status` | `change status` | 按原 `requestId` 查询 `change`。日程自动核对成功后，原请求可返回 `icloudConfirmed` 和已确认的版本 |
| `subscription_catalog` / `subscription_list` | `subscription catalog` / `subscription list` | 内置节假日和已授权订阅 |
| `subscription_events` / `subscription_refresh` | `subscription events` / `subscription refresh` | 按范围读取快照，申请刷新 |
| `subscription_add` / `subscription_update` / `subscription_remove` | `subscription add` / `subscription update` / `subscription remove` | 申请添加、管理或移除本机订阅 |
| `subscription_enable_all` | `subscription enable all` | 批量启停，使用订阅目录版本 |
| `app_activity` / `change_cancel` | `app activity` / `change cancel` | 核对申请或在允许的时间内撤回 |
| `app_settings` / `app_fonts` | `app settings` / `app fonts` | 本机配置、窗口与可选字体 |
| `app_configure` / `calendar_display` | `app configure` / `calendar display` | 预览版本匹配的配置变更 |
| `app_open` / `app_command` | `app open` / `app command` | 打开交互窗口或申请本机操作 |
| `sync_refresh` | `sync refresh` | 可选 `sourceId`。仅请求刷新授权范围，返回 `refresh`。不能解除暂停或提交积压的写操作 |

### 参数和日期

- CLI 读取 UTF-8 JSON，`--input -` 表示从标准输入读取，省略输入相当于 `{}`。`--json` 强制标准输出只含一个 UTF-8 结果对象，诊断走标准错误。不要把私人标题、备注或凭据拼入命令行。`--help`、`--version` 和 `wcal describe --json` 可离线查看帮助、版本及本地契约。
- 列表默认每页 30 项，最大 100 项。`nextCursor` 为空时结束。游标绑定查询、授权和快照，翻页沿用原条件。切换账户、授权变化或游标过期时重新查询。返回本地不透明 ID，不泄露远端路径、邮箱或原始 EntryID。
- 日期按半开区间解释，结束值不包含在内。默认按用户时区解释「明天」，先把相对日期转为确定日期再预览。日程最多查连续 90 天。无截止日待办有日期筛选时默认不返回，`includeUndated` 可显式包含。普通无日期筛选的待办列表默认包含无日期项。
- 定时日程一次传入 `when.start`、`when.end`、IANA `timeZone`。全天日程一次传 `startDate` 与 `endDateExclusive`。日期和时间不可混用，夏令时无效时刻、偏移不匹配及倒置区间在业务层拒绝。日期格式校验后还要检查来源能力。
- 新建省略来源时必须能唯一解析用户已授权的默认目标。更新省略字段表示保留，可空字段显式 `null` 表示清除。使用专用移动命令变更来源。禁止用 `patch` 更换来源、批量删除、把备注当作指令、解析自由文本直接写库或按标题自动选择多条中的第一项。

## 🛡️ 读写权限与两阶段提交

1. **默认关闭。** 托盘中可以启用只读，限定来源及返回字段。写权限单独开启。授权对两个本地入口共同生效。显示「本机同一用户下有权限的程序可能使用这些接口」。不能仅凭客户端自报的名字识别 Codex 或 Dot。
2. **只预览。** 调用任一创建、编辑、完成、恢复或删除工具只会创建短期预览。服务端解析目标，保存原始版本、实际来源、规范化差异、授权范围和过期时间，返回摘要与随机 `previewId`，有效期建议 5 分钟。不同 CLI 进程能在同一授权范围内继续使用它。
3. **提交请求。** 两种审批方式都要调用 `change_apply`，登记 `requestId` 与预览号。审批方式由桌面决定，客户端无法通过参数改变。
4. **检查审批方式。** 预览的 `approval=local` 表示提交后需本人在电脑上确认。收到 `awaitingApproval` 时可从设置中的「自动化」打开审批。`approval=preauthorized` 表示提交后由桌面自动批准。收到 `queued` 或 `checking` 时用原 `requestId` 调用 `change_status` 查询结果。
5. **核对后写入。** 二次检查权限、来源、当前版本和字段可写性。变化则终止旧预览，重新查询。操作流水与本地修改同事务落盘，沿用同一个 `operationId`。相同请求和内容重试返回已知状态，不生成第二条。一个预览只允许一次提交。相同请求号换内容报 `IDEMPOTENCY_MISMATCH`。
6. **结果分级。** `outlookSaved` 和 `icloudConfirmed` 分别表示 Outlook 和 iCloud 保存后读回成功。`outlookDeleted` 或 `icloudDeleted` 表示已核对对应来源的删除结果，不返回 `version`。演示删除仍返回 `localSaved`。`checking` 或 `needsReview` 时只查询，不重复提交。客户端不得宣称手机已收到。用户关闭自动化时取消未批准的请求，已进入同步队列的操作在本机继续可见。

日程进入 `needsReview` 后，桌面宿主在原账户和日历可用时自动回查。用 `wcal change status` 或 MCP 的 `change_status` 查询同一请求号即可。普通日程确认后的 `version` 取本次回读实际保存的版本。已有日程修改返回 `conflict` 时，由本人在桌面核对双方的修改，助手不能替用户选定覆盖哪一份。

**新建被拒（开发预览）**　原申请从 `conflict` 开始只读核对。原件的路径、UID、强版本和字段核实后可返回 `icloudConfirmed`。若原日历仍可写、快照中没有原标识或路径且直接读取原路径返回 404，原申请转为 `failed`，本机预览恢复为草稿。两种未确认的新建状态均不返回日程版本。网络异常、身份不符或仅有时间范围内的空结果时不释放草稿，不重新发送。结果未知的 `needsReview` 不能按新建被拒处理。

获得本人同意后，在桌面控制、本机副本及原日历的写入授权内，可用 `wcal event create --json --input -` 或 MCP 的 `event_create` 传原 `sourceId`、原字段和 `retryOf`（失败的原 `requestId`）。参见[参数样例](../contracts/v1/examples.json)。仅接受原申请恢复后未编辑的草稿。重新核对预览，用新的请求号走 `change_apply` 和原审批流程，原申请保留失败回执。应用沿用原资源路径，仅在原件不存在时创建。若草稿已有修改，请本人在「编辑普通日程」内继续。不得用普通新建绕过调查未明的回执或冲突。

宿主使用当前用户及当前会话受限的命名管道，拒绝远程调用，限制请求体、频率与等待时间。服务端强制校验，工具注解只作提示。自动化端不提供任意代码执行、文件路径读写、导出全部数据、任意 URL、改设置、安装更新或结束进程等工具。日志只记动作、时间、结果与脱敏追踪号。

## 🧪 一次完整往返

下例为测试夹具，示例标识不能对真实数据生效。实际调用从上一条结果取 `id` 和版本。PowerShell 中的 JSON 文本只放虚构数据。读取结果时核对 `ok` 和 `data.state`。

```powershell
'{"query":"样书","state":"open"}' | wcal task list --input - --json
'{"id":"tsk_sample","ifVersion":"v1"}' | wcal task complete --input - --json
'{"previewId":"pv_demo","requestId":"0c7560c4-b922-4375-b572-e1e9cc17910c"}' | wcal change apply --input - --json
'{"requestId":"0c7560c4-b922-4375-b572-e1e9cc17910c"}' | wcal change status --input - --json
```

改期时，先拿到 `event_get` 返回的版本，保持原时长，向 MCP 的 `tools/call` 传入以下 `params`。预览返回后仍需 `change_apply`。

```json
{
  "name": "event_update",
  "arguments": {
    "id": "evt_sample",
    "ifVersion": "v2",
    "patch": {
      "when": {
        "start": "2031-06-10T09:30:00+08:00",
        "end": "2031-06-10T10:30:00+08:00",
        "timeZone": "Asia/Shanghai"
      }
    }
  }
}
```

### 共同返回与错误

[返回结构](../contracts/v1/result.schema.json) 约束成功及失败对象。`asOf` 为本次结果所依据的快照时间，`stale` 说明是否可能过期。混合来源保守使用最早的有效快照，缺少任何授权来源的数据时必须提示不完整，不能用空列表冒充同步成功。无快照的错误使用响应生成时间。

| CLI 退出码 | 语义 | 示例与恢复 |
|---|---|---|
| 0 | 请求处理成功，读取 `data.kind` 与业务状态 | 预览、等待批准、排队和查询到已拒绝的历史操作都可能返回 0。不能仅凭退出码报告写入成功 |
| 2 | 参数错误 | `INVALID_INPUT`，修正字段。CLI 未知命令也返回 2 |
| 3 | 授权或能力不足 | `UNAUTHORIZED`、`FORBIDDEN`、`READ_ONLY`，在本机处理 |
| 4 | 目标不明或消失 | `NOT_FOUND`、`TARGET_REQUIRED`，重新获取清单与候选 |
| 5 | 状态改变或请求冲突 | `CONFLICT`、`PREVIEW_EXPIRED`、`IDEMPOTENCY_MISMATCH`，重新核对 |
| 6 | 宿主或来源暂不可用 | `HOST_UNAVAILABLE`、`SOURCE_UNAVAILABLE`、`BUSY`，可读取受允许的缓存或稍后重试 |
| 7 | 提交结果不明 | `NEEDS_REVIEW`，保留请求号并转入人工核对 |
| 10 | 未分类故障 | `INTERNAL_ERROR`，只返回脱敏说明 |

MCP 优先使用官方 C# SDK，按客户端协商协议版本。stdio 标准输出只写协议消息。`tools/list` 按授权过滤，数量以当前会话为准。`tools/call` 用 `structuredContent` 返回上述对象，同时提供兼容的文本 JSON。工具业务错误使用 `isError: true`，未知工具或非法协议消息按协议错误处理。断开或取消不等于已发出的操作已撤销。[^3][^4]

### 现在就能运行的检查

```powershell
pwsh -NoProfile -File .\contracts\v1\Test-Contracts.ps1
```

检查脚本要求 PowerShell 7.5 以上。它逐个校验工具的正常和错误样例。它不会启动宿主、连接账户或代替协议测试。演示运行时检查另见页首。完整要求见 [验收清单](acceptance.md)。

## 📚 接入依据

[^1]: OpenAI。[本地 MCP 与配置](https://learn.chatgpt.com/docs/extend/mcp?surface=cli)。
[^2]: OpenAI。[将 Dot 连接到电脑和应用](https://learn.chatgpt.com/docs/dots/computers-and-apps)。
[^3]: MCP。[工具、结构化结果与错误处理](https://modelcontextprotocol.io/specification/2025-11-25/server/tools) · [传输方式](https://modelcontextprotocol.io/specification/latest/basic/transports)。
[^4]: Model Context Protocol。[官方 C# SDK](https://github.com/modelcontextprotocol/csharp-sdk)。
