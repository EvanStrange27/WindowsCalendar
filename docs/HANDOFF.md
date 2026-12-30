# 开发交接

_2026-12-30 · 方案 2.0 · 分支 `codex/calendar-version-conflict` · [仓库首页](../README.md)_

## ▶️ 当前进度

**P6.49 · 新建日程冲突恢复**　原工作分支的修复已由 P6.48 吸收，本轮从 `origin/main` 的 `88bf5c5` 新建工作分支。新建被拒时没有旧版可比较，原窗口重新核对后仍只读。现已按原日历、资源路径及 UID 自动核对，匹配原件则确认，明确不存在则在同一事务恢复草稿。CLI 和 MCP 用 `event_create.retryOf` 重新预览原请求的未编辑草稿。不得自动重发或更改时长。

执行 `pwsh -NoProfile -File contracts/v1/Test-Contracts.ps1`、隔离 `dotnet build` 及 iCloud 和 WPF 用例、`scripts/Test-Automation.ps1 -ExerciseScope -CalendarOnly`。在 150% 缩放下定位并校正布局断言的半像素取整。用本机加密副本离线模拟原路径不存在、重启及重新暂存。使用 Node.js 24、marked 17.0.5 执行 `node scripts/Build-Docs.cjs`。

[应用提交 4026bbd](https://github.com/EvanStrange27/WindowsCalendar/commit/4026bbd35d6af1fb94bb7c0c8cf5936949d57785) 已推送并核对。执行一次 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex` 通过。正常退出、备份并原位更新后，`--check-installation` 通过，`--restart` 恢复了原账户模式、布局和权限。仅按本轮单条授权，在核实原地址不存在后用 CLI 重新预览、提交一次，CLI 与 MCP 均已回读确认。见[验收记录](acceptance.md)。本轮授权已用完，无需重发或再次重启。未核对手机端。后续若再遇新建冲突，先查原请求的状态、拒绝码和恢复项。此预览未打标签或发布。

**P6.48 · 日程自动核对与 v1.0.1**　从 `89bf4ff` 接续。核对 GitHub 分支后按文件吸收 [另一台电脑的修复](https://github.com/EvanStrange27/WindowsCalendar/commit/dcea78e) 与测试，保留 1.0.0 的完成时间、普通日程回读和新版更新助手。通过 `git diff` 和 `git merge-tree --trivial-merge` 检查分歧，保留移动后的本机元数据，统一记录普通编辑和移动实际确认的版本。已合并的回查覆盖同账户移动保留文件名、目标缓存及带附件的系列。加入定时回查、原位解锁、冲突比较和原请求号状态查询。没有补发结果未知的操作。

执行 `pwsh -NoProfile -File contracts/v1/Test-Contracts.ps1`，65 个工具共 203 例通过。用 `dotnet build` 编译隔离测试，在独立 STA 入口执行 `CalendarEditorChecks.Recovery` 和 `AutoReview`，用 `Desktop.Tests.dll --render-reminders` 核对桌面交互，用 `Test-Automation.ps1` 的隔离账户测试片段验证 CLI、MCP 同一回执。执行 `scripts/Prepare-Packages.ps1` 及 `-Runtime`、`pip check`、OSV 和 NuGet 依赖核对，未发现匹配问题。用 Node.js 24 和 marked 17.0.5 运行 `node scripts/Build-Docs.cjs`。

**[v1.0.1 已发布](https://github.com/EvanStrange27/WindowsCalendar/releases/tag/v1.0.1)**　从 [2232a74](https://github.com/EvanStrange27/WindowsCalendar/commit/2232a7482f2f8caff4707c6e6384aadbd93c9156) 快进 main，执行 `git tag -a v1.0.1` 和 `pwsh -NoProfile -File scripts/New-Release.ps1 -KeyName $keyName`。上传五件草稿资产，从 GitHub 下载后仅执行一次 `pwsh -NoProfile -File scripts/Test-Release.ps1 -Directory $download -VerifyApps`，通过后原样发布。已核对 Latest 和五件资产摘要。用 `git ls-remote` 和 `git rev-parse` 核对工作分支、main 及标签。

本机先用 `Get-Process`、`wcal.exe system status --json`、窗口及面板状态排查未完成操作，核对 510 件程序文件并备份待替换的 12 件。设置页正常退出，已验签包的 `--apply-update` 助手完成切换、自检及重启。原有 3 个客户端进程均保留，另开 MCP 会话跨升级回读成功。账户模式、授权、布局与三个来源正常。详见[验收记录](acceptance.md)。仅补记结果，无需再次重启。后续如有新的长期待核对案例，先查原回执与来源是否仍可核实。本轮未用真实账户写入测试。

**P6.47 · v1.0.0 正式发布**　[正式版](https://github.com/EvanStrange27/WindowsCalendar/releases/tag/v1.0.0) 与 [应用提交 34703da](https://github.com/EvanStrange27/WindowsCalendar/commit/34703dab13a8f6aa3c29e6f819b2d3b60d4ef2b3) 一致。Windows 本机在干净 main 用 `git tag -a v1.0.0`、`pwsh -NoProfile -File scripts/New-Release.ps1 -KeyName $keyName` 构建 x64 包并签署更新清单。只推送指定分支及该标签，用 `git ls-remote` 对照提交。经 GitHub API 上传并下载五件草稿资产，执行一次 `pwsh -NoProfile -File scripts/Test-Release.ps1 -Directory $download -VerifyApps`。发布同一草稿后只核对 Latest 元数据和五件资产的摘要。

使用同一包的更新助手原位更新本机。先检查 `Get-Process`、`wcal.exe system status --json`、面板状态及窗口，再按 ZIP 和 `Get-FileHash` 核对程序文件、备份 13 件。从设置正常退出，由已验签的助手执行切换、`--check-installation` 与 `--restart --settings`。6 个原有客户端进程保持运行。另建一条 stdio MCP 会话，跨升级用同一进程回读状态成功。三个来源就绪，权限和布局保持不变，已恢复备忘录窗口。仅补记结果并用 `node scripts/Build-Docs.cjs` 生成离线版，无需再次重启。

**P6.47 · v1.0.0**　从 `1e7ece7` 继续，用户指定本轮正式发布。备忘录标题显示修改时间，右键保留滚动和选择。正文链接可打开、复制、编辑或移除。完成页按完成日期与时刻跨清单倒序排列。CLI、MCP 共享相同字段及顺序，定位链接需指定版本并由本人操作。更新器允许保留正在读取旧程序的 Codex 连接。日程详情区分排队、发送、待核对和冲突，连接页读取日历时也会核对普通修改。

定点运行 `pwsh -NoProfile -File contracts/v1/Test-Contracts.ps1`、隔离 Python 的 `-I -B -X utf8 tests/ICloud.Tests/Reminders/test_worker.py`、`dotnet build` 后执行 `Updater.Tests.dll`、`Desktop.Tests.dll --render-reminders` 和 `pwsh -NoProfile -File scripts/Test-Automation.ps1 -ExerciseScope -DesktopOnly`。结果见[验收](acceptance.md)。打包前按[本地发布流程](release.md)核对依赖。另一台电脑的实际待核对状态未知。如有后续反馈，先让原电脑读取所选日程，区分结果不明和冲突。真实账户写回另需指定测试范围。

**P6.46 · 本机预览已更新**　程序提交 [9e7767b](https://github.com/EvanStrange27/WindowsCalendar/commit/9e7767bf46e9984a2e9923cdad2a76d0475fc330)。从干净提交运行一次 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`，全部通过。另运行隔离 Python 脚本，验证 375 次连续修改。用 `Get-FileHash` 和 ZIP 条目核对旧版和预览各 510 件，备份 12 件程序文件。检查当前窗口、草稿加密备份和待提交数，从设置正常退出，原位替换并执行 `--check-installation` 与 `--restart --settings`。

用 `Get-Process`、`wcal.exe system status --json`、`wcal.exe note document --input - --json`、独立 stdio 的 `tools/list`、`system_status`、`note_document` 和窗口自动化核对。单实例、原账户模式、三个来源就绪。指定原件与草稿均显示两张表，已回到原有草稿，未写入真实账户。详情见验收。仅以 `node scripts/Build-Docs.cjs` 补记验收，无需再重启。后续跨设备写回需另获明确的测试范围。未打标签、未发布。

**P6.46 · 手机表格显示、旧表增删行列和草稿兼容** 从 `84cf503` 开始。修复了两条独立路径。手机表格数据容器上已识别的空字段按原样保留。旧版在空表或文字很少时可能少算行列标记所需的字符编号，后续扩表被拒绝。现在核对原单元格及标记历史，增删行列和文字共用文档编辑标识。联网打开旧缓存或手动草稿时，按原件和子版本补全表格，保留继续输入的内容。桌面、CLI、MCP 共用处理逻辑，公开参数未变。

已执行 `python -I -B -X utf8 tests/ICloud.Tests/Reminders/test_worker.py`、`dotnet build tests/Desktop.Tests --artifacts-path <隔离目录> -p:NuGetAudit=false`、`dotnet <隔离目录中的 Desktop.Tests.dll>`，分别通过 55 和 1,464 项。单篇只读模拟见验收。已补充启动时目录尚未就绪的处理，运行 `node scripts/Build-Docs.cjs`。下一步从干净提交一次打包验证，检查双端扩表及安装后的旧草稿，保持原件不变。

**P6.45 · [v0.1.5 正式版](https://github.com/EvanStrange27/WindowsCalendar/releases/tag/v0.1.5) 已发布并原位安装** 标签 `189dd53`。接续 `ce8f4f1`，在原草稿解压目录完成此前未执行的 `Test-Automation.ps1 -ExerciseScope` 和 `Test-PreviewLauncher`。两端的授权范围、删除、订阅、日程、待办、提醒事项、备忘录与托盘全部通过。GitHub 已将同一草稿公开为 Latest，五件资产与候选摘要一致。仅补充测试和文档，标签、程序和包均未修改。

本机已备份 16 件旧程序文件，从设置正常退出旧版后替换 16 件、新增 3 件，核对 510 个程序文件，自检后以原账户模式重启。单实例、三个来源就绪，无排队或待核对。实际窗口验证快捷方式和定位、置顶分组、居中时间、直接勾选与单元格修改。授权的唯一临时笔记已恢复测试内容并移至「最近删除」，从 iCloud 再次读回原始附件一致。唯一临时日程已确认删除，无遗留清理。旧记录仅查格式。现有助手连接可能保留旧清单，重新连接可按实际授权发现工具，无需重新授权。未做 iPhone、iPad 屏幕端复核。后续如有设备侧反馈按格式和具体版本复现，不沿用本轮临时测试授权。

**P6.44 · Codex 接入脚本校正** 接续 `189dd53`。v0.1.5 已在 Windows 本机构建并签署更新清单。GitHub 草稿下载后单次执行 `Test-Release.ps1 -Directory $download -VerifyApps`。前面的套件及双端演示通过，Codex 脚本仍断言 20 个工具，实际已扩展到 25 个，验收在此中断。保持草稿、标签和五件资产不变，只改外部测试和说明。`node --check scripts/Test-Codex.mjs` 和原解压目录的 `Test-Automation.ps1 -ExerciseCodex -ExerciseLifecycle` 通过。剩余作用域和托盘项完成前不发布。

**P6.43 · v0.1.5 发布准备** 接续 `eb0c4c5`。更新版本、升级权限提示、助手速查与包内说明，契约检查新增 MCP 名称和完整 CLI 命令逐项核对。执行 `Test-Contracts.ps1`、包源检查、`pip check`、依赖公告和许可检查、源码路径与增量历史检查，通过。上个正式版 v0.1.4，远端 main 尚在 `fb3b027`，无同名标签或草稿。下一步快进 main，在 Windows 本机签署候选，仅对下载的草稿执行一次正式验收。公网发布、安装和虚构笔记回收待核实。

**P6.42 · 离线演示备忘录** 接续 `38e8deb`。本机文档使用可点选的清单和可另存的文件，兼容旧圆圈标记。演示模式经明确授权后可用 CLI 与 MCP 分页查询、分块导出、回写完整结构并管理文件夹。`Test-Contracts.ps1`、隔离 WPF、`scripts/Test-Automation.ps1 -ExerciseDemoApprovals` 通过。首轮发现审批目标缺少演示标识，已修正。下一步更新正式版说明并核对来源和安装包。

**P6.41 · 恢复本机副本** 接续 `543c8d5`。三端通过同一份草稿、冲突和待核对副本定位本机内容。CLI 和 MCP 另须授权标题读取及打开核对，移除还要来源删除权限和本人确认。未开放自动覆盖冲突或重试不确定写入。执行契约、WPF 和桌面双端检查通过。只读核对经同意的虚构笔记版本未变。下一步核对离线演示和发版文档。

**P6.40 · 来源偏好** 接续 `541a724`。在桌面控制和具体来源两重授权内查询偏好、切换显示、调整自动刷新和申请修改默认新增位置。复用本机已核验的连接、清单对象与保存路径，不重新登录。契约、隔离 WPF 和两端运行时均通过。下一步核对本机草稿、冲突入口和发布资料。

**P6.39 · 三端排序与窗口定位** 接续 `32b2150`。CLI 和 MCP 可在授权范围内调整本机待办顺序、多标签筛选、查笔记摘要，以及定位日程、待办、桌面小组件和单篇备忘录。窗口请求不代替用户做出登录或授权决定。契约、独立双端桌面与云端夹具、WPF 通过。下一步覆盖来源偏好并按正式包一次验收。

**P6.38 · 节假日与 ICS 自动化** 接续 `c7616ec`。独立提供订阅查询及管理授权。两端可读取节假日目录、订阅状态和快照，下载内嵌原件，修改颜色、节气、刷新、代理、可见性，批量启停、移除。订阅地址不进入查询、回执或审批预览，代理修改和添加、移除仍须本人核对。执行 `Test-Contracts.ps1`、`scripts/Test-Automation.ps1 -ExerciseScope -SubscriptionOnly` 和 Desktop 隔离测试通过。没有读取私人订阅，下一步核对窗口导航、来源和本机排序等能力。

**P6.37 · 本机桌面控制** 接续 `94a4143`。本机权限独立且升级默认不开启。`app_settings`、`app_fonts`、`app_open`、`app_configure`、`calendar_display`、`app_command`、`app_activity` 和 `change_cancel` 接入同一实例，保留本机审批、字段隔离、请求回执和版本核对。启动先恢复本机设置授权，账户必须等对应提供者实际核验。已执行 `Test-Contracts.ps1`、`scripts/Test-Automation.ps1 -ExerciseScope -DesktopOnly` 和 WPF 测试，通过。没有改动实际登录启动项或发出退出、同步请求。继续接入订阅管理与来源选择。

**P6.36 · 授权范围内刷新备忘录** 接续 `c1bced8`。`sync_refresh` 支持只授权备忘录、指定一个来源或按授权范围拉取，和窗口共用账户锁、目录及置顶缓存，不启动写队列。`system_status` 只在核对目录后给出备忘录的 `lastRead`。已执行 `Test-Contracts.ps1`、`scripts/Test-Automation.ps1 -ExerciseScope -CloudOnly` 与 Desktop 隔离测试，均通过。下一步接入本机设置及订阅控制。

**P6.35 · 日程和 Outlook 待办三端联通** 接续 `74493de`。按 v1 契约先行补齐日程多提醒、行程时间、链接独立授权、时区、重复、单次及整组编辑、复制、跨日历移动，以及经典 Outlook 待办优先级、按需查询任务备注和同存储移动。沿用桌面校验、审批与唯一写入者。重复日程提交后重新拉取同系列，避免下一次直接使用旧版本。已执行 `Test-Contracts.ps1`、隔离项目测试、`scripts/Test-Automation.ps1 -ExerciseDemoApprovals` 与 `-ExerciseScope`，均通过。未向真实日历或 Outlook 写入。接着核对备忘录目录刷新、桌面及订阅控制。

**P6.34 · 提醒事项。** 接续 `999b8ef`。两端支持清单、分区、子任务、筛选、移动、旗标、紧急、优先级、重复、位置、网址、标签和图像上传。`source_list` 标明 `provider`。标签、位置和链接使用新字段授权。分项执行 `pwsh -NoProfile -File contracts/v1/Test-Contracts.ps1`、`dotnet build`、桌面与 Python 测试、`scripts/Test-Automation.ps1 -ExerciseDemoApprovals` 和 `-ExerciseScope -CloudOnly`、`node scripts/Build-Docs.cjs`。接下来补齐日程、Outlook 任务及桌面操作。

**P6.33 · 备忘录双端编辑。** 接续 `953c4cf`。`note_document` 按版本分段读结构，`note_create`、`note_update` 直接提交编辑操作或用上传号提交长文。文件权限单列，移动、恢复和建文件夹均由桌面审批和提交。完成 `pwsh -NoProfile -File contracts/v1/Test-Contracts.ps1`、`dotnet build`、桌面及 Python 分项测试、`pwsh -NoProfile -File scripts/Test-Automation.ps1 -ExerciseScope -CloudOnly` 和 `node scripts/Build-Docs.cjs`。接下来按同一约定补齐提醒事项、日历和桌面命令，最后验收正式包。

**P6.32 · 日程附件。** 接续 `705ce21`。桌面支持选择、拖入、预览、另存、替换和移除。原件、离线草稿、队列、单次及系列编辑、复制和冲突比较均保留附件。回执丢失后只重新下载核对。CLI 和 MCP 共用按来源与版本检查的文件传输，旧授权不自动获得附件权限。已运行 `pwsh -NoProfile -File contracts/v1/Test-Contracts.ps1`、分项构建及测试、`scripts/Test-Automation.ps1 -ExerciseDemoApprovals` 和 `-ExerciseScope`、`node scripts/Build-Docs.cjs`。详情见验收。接下来补齐其他桌面功能的两端入口，按要求在本机签署下个正式版并对草稿验收一次。

**P6.31 · 小组件右键与接口约束。** 接续 `036e991`，移除面板级右键直接打开设置的处理，改由 WPF 路由行菜单、卡片菜单及组件间隙的设置菜单。中文行内文字、普通标题、待办栏和卡片背景加入浅色与深色回归。`AGENTS.md` 明确现有与新增桌面能力均须覆盖 MCP 和 CLI。日程附件、双端补齐和本机合包验收在后续步骤进行。

**P6.30 · 编辑边界与回执校验。** 接续 `c9bcd65`。已处理列表续行、在清单前插入、标题分段、拖放和粘贴、加密存档内重复媒体、版本匹配的预览保留和上传结果不明时的逐字节核对。未知历史只显示可核实的样式，不用它写回。`dotnet build tests/Desktop.Tests --artifacts-path <隔离目录> --no-restore` 和 `dotnet <隔离目录中的 Desktop.Tests.dll>` 通过 1400 项，`python -I -B -X utf8 tests/ICloud.Tests/Reminders/test_worker.py` 通过 50 项，`node scripts/Build-Docs.cjs` 更新离线版。已核实运行中旧预览、三类来源和无待处理操作。新增任务为日程附件，接下来用隔离测试与单条授权的虚构日程核验，完成后合并更新预览并检查真实快捷方式。临时备忘录待安装核验后移至最近删除。

**P6.30 · 持续输入与带格式单元格。** 接续 `572760b`。每个加密账户存档独立生成本地命名空间，每篇文档只用一个本机编辑标识，表格单元格沿用已有字符样式。读取旧缓存时重新核实缺少结构的正文。`python -I -B -X utf8 tests/ICloud.Tests/Reminders/test_worker.py` 通过 49 项，`dotnet build tests/Desktop.Tests --artifacts-path <隔离目录> --no-restore` 和 `dotnet <隔离目录中的 Desktop.Tests.dll>` 通过 1387 项，另执行 `--render-reminders` 核对表头、勾选和置顶时间。虚构样本宿主验证局部加粗、链接、文字拆分和新附件。`node scripts/Build-Docs.cjs` 更新离线版。下一步核对编辑边界、队列容量和安装版本。

**P6.30 · 桌面富文本和加密队列。** 接续 `472a8c5`。正文改用可编辑段落、勾选框、单元格与媒体控件。草稿、离线预览和发送回执保留样式与媒体。仅改表格时保留原始正文字节，其他段落变更时保留跨段样式。`dotnet build tests/Desktop.Tests --artifacts-path <隔离目录> --no-restore` 和 `dotnet <隔离目录中的 Desktop.Tests.dll>` 通过 1385 项，另用 `--render-reminders` 检查虚构数据宽窄窗口。`python -I -B -X utf8 tests/ICloud.Tests/Reminders/test_worker.py` 通过 46 项。`node scripts/Build-Docs.cjs` 更新离线版。临时笔记的控件写入、移入最近删除与恢复和旧样本只读结果见验收。接下来复核持续编辑与单元格格式，更新本机预览，结束时将同一条临时笔记移入最近删除。

**P6.30 · 快捷方式反馈与定位。** 接续 `0b11a10`。用系统桌面目录、Shell 属性和目标参数核对既有入口。设置按钮现在补齐缺项，保留同名文件，明确显示新建、已有、失败结果并可在资源管理器中选中图标。`dotnet build tests/Desktop.Tests --artifacts-path <隔离目录> --no-restore` 和 `dotnet <隔离目录中的 Desktop.Tests.dll>` 通过 1369 项。`node scripts/Build-Docs.cjs` 更新离线版。新版真实按钮和定位仍待原位安装后验证，下一步接入备忘录编辑器、自动存稿及队列。

**P6.30 · 结构化备忘录后台。** 接续 `81fe827`。桌面专用结构化请求保留原生段落、文字样式、编辑历史和关联对象，以一个版本受限的原子批次提交。移动和移入最近删除仅更新归属。固定版 Python 环境运行 `python -I -B -X utf8 tests/ICloud.Tests/Reminders/test_worker.py` 通过 45 项。默认账户唯一临时笔记的格式、清单、表格、图片、文件已实测并复读，详见验收。`node scripts/Build-Docs.cjs` 生成离线版。接下来接入桌面控件、草稿和队列，修复快捷方式反馈，再更新应用验证，最后将该临时笔记移入最近删除。未修改旧笔记。

**P6.30 · 置顶分组与最近同步。** 从 `fb3b027` 新开 `codex/p630-rich-notes`。核对 Git 分支和远端默认分支后一致。读取独立的私人置顶索引，打开、预览和写入回执保留置顶。时间来自该版本的成功核对。运行 `python -I -B -X utf8 tests/ICloud.Tests/Reminders/test_worker.py` 通过 39 项，`dotnet build tests/Desktop.Tests --artifacts-path <隔离目录>` 和 `dotnet <隔离目录中的 Desktop.Tests.dll>` 通过 1366 项，`node scripts/Build-Docs.cjs` 生成离线版。默认账户只读核对结果见验收。接下来实现原生样式、清单、表格及媒体的往返，尚未写入真实测试笔记或更新预览。

**v0.1.4 · 正式版准备。** 接续 `4d90708`，汇总 P6.23 至 P6.29。用 `git status -sb`、`git remote -v`、`git log -5 --oneline`、`git ls-remote` 和 GitHub Releases API 核对工作分支领先 main 38 个提交，远端没有同名版本。核对发布公钥、源码范围并更新版本与说明，运行 `node scripts/Build-Docs.cjs`。按本次要求跳过测试。下一步快进 main，创建带注释的标签，在 Windows 本机构建、签署清单并上传五件资产。

**P6.29 · 已原位更新并验证桌面冷启动。** 程序提交 [4474734](https://github.com/EvanStrange27/WindowsCalendar/commit/447473411660f184c1786f64f497fd429494c59a)。从干净分支执行一次 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`，全部通过。用 `Get-FileHash` 和 ZIP 清单逐件核对两版各 507 件，检查编辑窗口、待处理操作和占用，备份 9 件并从设置正常退出。原位更换 9 件，复核安装及 `--check-installation`。从开发环境以 `--restart --settings` 启动，确认首进程交给资源管理器。再次核对两份本机备份，原重定向目录的 18 件文件完整移入本机备份区。

分别正常退出后，通过资源管理器打开桌面主程序和日历快捷方式。用 `Get-CimInstance`、`Get-Process`、设置和日历侧栏、`wcal.exe system status --json`、`wcal.exe describe --json`、新建 stdio 的 `tools/list` 与 `system_status` 核对原账户、订阅、权限、显示和单实例，详见验收。程序保持账户模式常驻，原面板可见。未退出 Outlook、修改真实记录、打标签或发布。运行 `node scripts/Build-Docs.cjs` 补记结果，无需再次重启。提醒事项与备忘录已实测常驻时的转交，单独冷启动仅检查参数。后续若出现两套都有编辑的旧资料，需先分别核对，未做自动合并。

**P6.29 · 桌面快捷方式与账户目录。** 接续 `c814ad2`。通过 `GetFinalPathNameByHandle` 对照桌面和开发环境，确认原安装程序相同，数据写进了不同目录。退出状态下验证加密配置、备份及队列后恢复桌面资料。用资源管理器打开主快捷方式，核对设置和 `wcal.exe system status --json`，结果见验收。新增首次启动写入位置检查，命中包缓存时仅向桌面转交一次。用 `dotnet build` 和隔离宿主验证实际转交和临时文件清理。运行 `dotnet build tests/Desktop.Tests --artifacts-path <隔离目录> -p:NuGetAudit=false` 及 Desktop.Tests.dll，1364 项通过。运行 `node scripts/Build-Docs.cjs`。下一步合并打包验证，原位更新后对照开发环境和桌面冷启动，检查账户、订阅与窗口。未修改接口或真实账户记录。

**P6.28 · 本机已升级，指定原件已复核。** 程序提交 [d22663d](https://github.com/EvanStrange27/WindowsCalendar/commit/d22663d0c0ccba8b7b9ba2384ab21199149c43f4)。从干净分支执行 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex` 一次，构建和验证通过。用 `Get-FileHash` 和 ZIP 清单核对旧版 506 件、新版 507 件。核对账户状态、待处理数、文件占用及只读窗口，备份 12 件，正常关闭只读预览并从设置退出。原位替换 12 件、新增 1 件，安装自检通过后以原路径 `--restart --settings` 重启。原先面板可见，磁盘记录为隐藏，正常退出按可见状态写回。通过托盘隐藏再恢复，复核可见性与保存的设置均与升级前一致。未退出 Outlook，未改网络，未打标签或发版。

用 `Get-Process`、`wcal.exe system status --json`、`wcal.exe describe --json`、新建 stdio 的 `tools/list` 和 `system_status` 核对单实例、原账户模式、连接及权限。安装版 CLI 的 `note list`、`note get` 和 MCP 的 `note_list`、`note_get` 按原标识及当前版本只读复查，均返回可写。独立只读会话核对加密备份，全部原字段相同。备份和四份回执只在本机保留，已核对 Windows 当前用户可解密。备忘录窗口关闭期间，从托盘执行「全局同步」，核对日历、提醒事项和备忘录目录的读取时间均已更新。窗口保持关闭，3 分钟定时刷新再次更新目录。打开安装版备忘录，默认账户已展开，指定笔记标题及正文与备份一致，编辑、移动和移至最近删除可用，三栏与专注模式均无保存按钮和同步进度。未再次修改真实记录。

另一账户的 `note_folders` 返回 `SOURCE_UNAVAILABLE`。用 `dotnet build` 构建隔离目录探针，仅读文件夹父级，服务返回 `NotesZoneNotFoundError`。应用每小时再次核对，可用托盘立即刷新。未改该账户设置。后续如该账户的新版备忘录可用，再核对真实双账户目录。尚未核对手机屏幕和实体键盘的输入法候选交互。表格及清单按文本插入，暂不支持上传附件。运行 `node scripts/Build-Docs.cjs` 更新离线版。仅补结果无需再次重启。

**P6.28 · 连续编辑和旧存档。** 接续 `e6630a7`。修复手机段落拆分后的样式串用和窄窗列表裁切，选择旧只读缓存时重查权限，连续编辑按原件回执衔接。补齐标题分段、跨行粘贴、输入法组词、列表标记和离线撤销。订正来源窗口与说明中残留的确认文案。执行 `python -I -B -X utf8 tests/ICloud.Tests/Reminders/test_worker.py`，38 项通过。另用隔离脚本验证 700 组虚构文档，使用本机加密备份离线核对一次编辑往返。执行 `dotnet build tests/Desktop.Tests --artifacts-path <隔离目录> -p:NuGetAudit=false` 及 Desktop.Tests.dll，1359 项通过。另用 `--render-reminders` 核对纯样例三栏、专注、窄窗和深色。运行 `node scripts/Build-Docs.cjs`。未在实体键盘验证输入法。下一步按本机流程打包、替换与复核，真实笔记仅做只读检查。

**P6.28 · 只读订阅。** 接续 `1835356`。添加时先校验链接格式、加密保存和显示本机行。移除即时生效，可从托盘撤销。慢读取不锁设置页，重复刷新合并，取消的响应不恢复已移除订阅。运行 `dotnet build tests/Desktop.Tests --artifacts-path <隔离目录> -p:NuGetAudit=false` 和 Desktop.Tests.dll，1337 项通过。运行 `node scripts/Build-Docs.cjs`。仅使用模拟 ICS 服务。下一步复查备忘录旧缓存与连续输入，再原位更新预览。

**P6.28 · 日程和 Outlook 待办。** 接续 `a6c2e6a`。桌面表单和快捷操作先持久化并更新预览，移除同步确认与等待。应用重取原来源并回读，断网时保留画面，暂停写入。运行 `dotnet build tests/Desktop.Tests --artifacts-path <隔离目录> -p:NuGetAudit=false` 和 Desktop.Tests.dll，1335 项通过。用同一方式构建并运行 Core.Tests.dll，128 项通过。运行 `pwsh -NoProfile -File .\contracts\v1\Test-Contracts.ps1`，24 个工具 94 例通过。运行 `node scripts/Build-Docs.cjs`。仅用虚构账户验证。下一步补齐只读订阅、复查备忘录边界并升级本机预览。

**P6.28 · 提醒事项。** 接续 `38325b6`。编辑器完成即返回，列表、行内编辑、快捷操作、分区及批量完成使用同一份加密队列。发送前落盘，后台按版本提交，保留需核对的本机副本。删除后可从托盘撤销。执行 `dotnet build tests/Desktop.Tests --artifacts-path <隔离目录> -p:NuGetAudit=false` 和 Desktop.Tests.dll，更新原有「勾选后回退」断言，1310 项通过。延迟回执、临时网络故障、无回执的重启、依赖新清单的创建及撤销使用隔离账户。没有对真实提醒事项写入。运行 `node scripts/Build-Docs.cjs`。下一步接入日历和 Outlook 后台提交，做整体验证并原位升级。

**P6.28 · 备忘录后台提交和托盘。** 接续 `2680c0d`。备忘录停笔、切换、关窗都加密排队，分账户后台刷新与提交，回执丢失只回查。重排三栏、专注编辑和窄窗工具，修正旗标任务的来源对齐。新增托盘「全局同步」和无弹窗撤销。运行 `dotnet build tests/Desktop.Tests --artifacts-path <隔离目录> -p:NuGetAudit=false` 及 Desktop.Tests.dll（另用 `--render-reminders` 看虚构数据）。发现未应用的存储设置会阻止原只读刷新，修正后 1274 项通过，包括编辑中延迟回执、关窗、断网、撤销和隐藏的来源选择窗口。运行 `node scripts/Build-Docs.cjs`。未改公共接口。下一步将提醒事项、列表、日程和待办编辑路径都改为本机先行，核对后台失败及预览升级。

**P6.28 · 修复手机创建的备忘录。** 接续 `607f5cd`。为无短标识的私人记录及 gzip 文档保留原段落、历史和元数据。桌面无感同步约束已写入 AGENTS.md。执行 `python -I -B -X utf8 tests/ICloud.Tests/Reminders/test_worker.py` 37 项通过。用 `dotnet build` 构建隔离宿主并运行指定笔记往返，备份后按原标识修改、移至最近删除、恢复，重新读取全部原字段一致，见验收。运行 `node scripts/Build-Docs.cjs`。未对照手机显示。下一步接入后台队列、侧栏、编辑器和托盘全局同步，再按约定更新本机预览。

**P6.27 · 本机已更新并核对真实笔记。** 代码 [5b02d61](https://github.com/EvanStrange27/WindowsCalendar/commit/5b02d6149a4bd0ac9a72dd55f94bea18fddf3ba9)。在首轮发现启动缩放问题后，仅补跑 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyStartup`，新包版本、图标、自检、缩放、重启、MCP 重连、来源范围和托盘均通过。用 `Get-FileHash` 和 ZIP 条目核对旧版 505 件及新版 506 件。检查无待处理操作和编辑窗口，备份 11 件后从设置正常退出，替换 11 件、新增 1 件，离线自检通过后以原路径 `--restart --settings` 重启。日历、提醒事项、备忘录快捷方式均从桌面实开，窗口图标和日期直达通过。再次核对 `Get-Process`、`wcal.exe system status --json`、`wcal.exe describe --json` 和新开 stdio 的 `tools/list`、`system_status`。原账户、布局和权限保留，仍为 24 个工具。

用户允许用临时笔记测试。仅在账户 1 的默认私人文件夹创建一条随机标记的测试笔记，桌面编辑和回读、CLI 版本核对及反向修改、窗口自动刷新、重新打开缓存、桌面移入最近删除均通过。CLI 与 MCP 按测试标识复查正常列表为空。未改已有笔记，未清空最近删除。仅在隔离数据上验证断网、冲突和新建文件夹。没有改动网络或退出 Outlook。设置检查显示最新稳定版 v0.1.3，无更高签名版可做在线自升级。未打标签或发布。下一次实际正式版更新时核对跨版本安装及回退。本次只补验收记录，无需再次重启。

**P6.27 · 补验启动。** 在 `26a0534` 运行 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`，离线套件及 CLI、MCP、Codex 审批通过，启动检查发现 DPI 回退。用 GetWindowDpiAwarenessContext 对比原版 4 和预览 2。将安装自检的 WPF 加载移出 Main，隔离构建和演示进程复测面板与设置均为 4。原程序未动。下一步用 `-SelfContained -VerifyStartup` 重新核对包、离线自检和余下的启动、范围及托盘检查。该参数只供本机补验，不能用于正式候选。

**P6.27 · 备忘录和统一外观。** 接续 `c57c358`。账户窗口默认选择 iCloud 账户 1，加密存档替代本机入口，旧文件保留。支持离线草稿、版本检查、保留元数据的编辑、局部修改、单独检查移至最近删除和新建文件夹。三窗统一工具栏和文字大小，重绘备忘录工具图标并检查设置浅深色。执行 `dotnet build tests/Desktop.Tests --artifacts-path <隔离目录> -p:NuGetAudit=false`、Desktop.Tests.dll（另用 `--render-reminders` 检查虚构界面），1240 项通过。Python `-I -B -X utf8 tests/ICloud.Tests/Reminders/test_worker.py` 34 项通过，`pwsh -NoProfile -File contracts/v1/Test-Contracts.ps1` 24 个工具的 94 项通过。未改公共接口。下一步合并构建和验证，备份并原位更新，再用获准的随机测试笔记核对真实写入。

**P6.27 · 桌面和更新。** 接续 `eafb20a`。精简托盘，增加日期直达、整点避让、窗口小图标与日期绘制，设置使用分组导航。手动检查可确认下载、验签、备份变化的文件并重启。用仓库 SDK 运行 `dotnet build tests/Desktop.Tests --artifacts-path <隔离目录> -p:NuGetAudit=false` 和隔离的 Desktop.Tests.dll，通过 1220 项。运行 `dotnet run --project tests/Updater.Tests` 与 Core.Tests（同样使用隔离目录、关闭 NuGetAudit），93 和 128 项通过。WindowsCalendar.exe --check-installation 返回 0。旧的 UI 自动化找不到分页控件，已补页签导航，等预览复测。未对真实安装执行正式版升级。下一步接入备忘录离线存档、云端编辑和文件夹，统一三窗样式，执行预览。

**P6.26 · 本机预览验收完成。** 在干净提交 [996b538](https://github.com/EvanStrange27/WindowsCalendar/commit/996b53854f3c8cf74cfdf081e15f01f4993a6cca) 上执行一次 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`，x64 自包含预览通过。用 `Get-FileHash` 核对两个 ZIP 和逐件文件，备份 10 件后从设置退出，更新并以原账户模式 `--restart --settings` 启动。核对 `Get-Process`、`wcal.exe system status --json`、`wcal.exe describe --json` 与新建 stdio 会话的 `tools/list`、`system_status`。原有自动批准选项、13 项已开放工具、连接、面板和 Outlook 均保留。桌面 3 个快捷方式已实际创建并分别从资源管理器入口验证。原程序仍常驻。备忘录授权未启用，提醒事项和日历的旧局部授权未扩展。没有发布正式包或打标签。仅补验收记录无需再次构建和重启。

**下一步**　在第二个账户可访问新版备忘录后再核对其目录。对照 Apple 设备验证跨设备到达和格式保真，真实写入需遵守约定范围。此轮以 iPad 参考图和此前留存的 Mac 交互测量为准，本轮未能重新连接 Mac。云端置顶、复杂文档编辑、共享与日历邀请收件箱尚未实现。

**P6.26 · 三个桌面入口和账户自动化。** 接续 `29b4b2b`。日历、提醒事项和备忘录以用户提供的 iPad 布局为主，改为独立任务栏窗口和桌面入口。请求、账户读写与审批仍由同一桌面进程处理。日历显示偏好单独加密保存。账户授权覆盖隐藏及日后接入的来源，旧局部权限保持原范围。提醒事项接入任务工具，备忘录增加六项工具，桌面保留版本冲突输入。独立图标由本机提供，仓库只含随日期绘制的日历图标代码，不打包 Apple 资源。

`pwsh -NoProfile -File contracts/v1/Test-Contracts.ps1` 通过 24 工具、94 项样例。`pwsh -NoProfile -File scripts/Test-Automation.ps1 -ExerciseScope` 在虚构账户上通过 CLI 和 MCP 读写、审批与撤权测试。使用 `dotnet build tests/Desktop.Tests --artifacts-path <隔离目录> -p:NuGetAudit=false` 并运行 Desktop.Tests 与 `--render-reminders`，通过 1219 项 WPF 检查及虚构数据渲染。在 Windows 11 独立演示会话中核实三个窗口标识、阴影、快捷方式再次激活与缩放。下一步用同一干净提交生成并验证本机预览，保留原授权与连接。未以自动化接口写入真实账户。

**P6.26 · iCloud 备忘录核验。** 接续 `b6517d4`。目录保留默认文件夹、私有范围与不透明版本，区分尚无数据区、会话、限速和读写失败。运行 `python -I -B -X utf8 tests/ICloud.Tests/Reminders/test_worker.py` 通过 31 项。用隔离的 .NET 探针依次调用正式客户端的 browse、create、open、update、trash 和再次读回，实际范围见验收。下一步接入按账户授权、CLI 和 MCP，再验证界面及预览。

**P6.25 · 本机预览、账户顺序与只读复核。** 在干净提交 [f2c8e14](https://github.com/EvanStrange27/WindowsCalendar/commit/f2c8e14bd54966bad26e218e1d5fa1a8ee18a4c5) 上执行一次 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`。自带运行时的 x64 预览通过，`0.1.3+f2c8e14bd54966bad26e218e1d5fa1a8ee18a4c5` 已按原路径、原模式重启。用 `Get-FileHash`、`Get-Process` 和 `wcal.exe system status --json` 核对文件、单实例、授权与原有连接，确认新布局出现在选择器中，保留原布局。按用户要求交换两个已保存账户的显示顺序，加密备份后逐字段核对，未更改各自的日历范围或默认新增目标。只读检查发现此前被拦截的是多种显示提醒、附带的结构化地点和重复实例，已覆盖本次样本。补验时运行单独的隔离演示窗口，四栏时间线右击日期与新建页、提醒事项的时间一致。未对真实来源发出修改，也未读取真实备忘录。下一步仅在明确测试范围内进行跨设备写回验收。无需因本次验收文档重启或重新打包。

**P6.25 · 按完整原件移动 iCloud 重复系列。** 接续 `df395a9`。在「编辑 → 整个系列 → 日历」中可跨已连接的可写目标移动完整系列，单次与其他字段变更分开提交。源和目标分别核对目录权限、原始文档、强版本、发生键、系列规则与全部例外。操作有同组草稿、同 UID 冲突或结果不明时不重发。`dotnet run --project tests/<项目> -c Debug --no-restore` 通过 ICloud.Tests 531、Storage.Tests 168、Desktop.Tests 991 项，另导出桌面渲染。未对实际账户做移动。下一步核对打包清单、原安装与预览验证。

**P6.25 · 离线演示的重复日程浏览。** 接续 `c8dd62d`，共享原时区下的重复规则计算。日历、时段详情与摘要显示各次时间，离线演示不复制数据库行，修改与删除显示整组范围。服务端提供的实例和订阅不再展开。同步预览包说明。`dotnet run --project tests/Desktop.Tests -c Debug --no-restore` 通过 984 项。沿用同一个隔离数据库复测跨年每十天重复及点击第二次的详情，结果正确。下一步核对跨账户移动与复杂规则的能力边界，执行本机预览。

**P6.25 · 日历、提醒事项和备忘录独立窗口。** 接续 `97523aa`。在有授权的 Mac 上通过 SSH 与「系统事件」核对三款原生应用的窗口、侧栏与工具栏尺寸。Windows 实现共用本机数据、主题、隐私状态和写入队列。加入第六种组合、备忘录本机加密编辑及按账户打开 iCloud，重做日程详情、新建与编辑页面，提供彩色时段预览、日期弹窗和时间滚轮。`dotnet run --project tests/Desktop.Tests -c Debug --no-restore` 通过 979 项，同项目 `--no-build -- --render-reminders` 成功导出虚构数据界面。独立演示进程中实测月历跨周拖动、待办排序、备忘录重开与跨年时间联动。发现演示日程保存了重复规则但没有展开后续日期，下一步修正并复测，再生成预览。云端写入和真实备忘录仍未测试。

**P6.25 · 私有备忘录的隔离通道。** 接续 `9840968`，在固定版本的本机 Python 工作进程里新增备忘录操作。列表仅请求元数据，用户点开后读取一条正文。写入要求本机已验证的会话、私有资料、受支持的纯文本与原版本，核对目标并读回。锁定条目不返回摘要或正文。`dotnet run --project tests/ICloud.Tests -c Debug --no-restore` 通过 518 项，`.tools/reminders-py/Scripts/python.exe -I -B -X utf8 tests/ICloud.Tests/Reminders/test_worker.py` 通过 30 项，包括调用真实 SDK 序列化并在网络适配器之前模拟失败。尚未读取或修改实际笔记。下一步将三款桌面窗口和手动读取入口接入主应用。

**P6.25 · 编辑系列与保留例外。** 承接 `c1cdce2`。普通日程可原位增加重复，已有系列区分单次和整个系列。整组调整走独立的发送记录，核验原件、稳定标识、强版本、原始例外与修改后规则。在旧例外会丢失、同组有草稿或不明写入时拦截。支持 DURATION、RDATE 和同组单次取消。执行 `dotnet run --project tests/<项目> -c Debug --no-restore`，ICloud.Tests 507、Storage.Tests 162、Core.Tests 128、Desktop.Tests 784 项通过。没有真实写入。下一步制作日程详情与编辑界面并接入两种作用范围。

**P6.25 · 自定重复与复杂条件。** 承接 `b838713`。新增共享的自定重复窗口，提醒事项可组合间隔、星期及序数、月份和日期、年内周次、年内第几天、匹配位置、次数及每小时。现有规则无法完整解析时只改独立字段，保留原规则。日历按本地或指定时区计算星期、周次、年内日期和时分秒组合，保留原 UTC 截止时刻。运行 `dotnet run --project tests/ICloud.Tests -c Debug --no-restore`、同参数 `tests/Desktop.Tests`、`--render-reminders` 和 `python -I -B -X utf8 tests/ICloud.Tests/Reminders/test_worker.py`，499、784、22 项检查通过并查看自定重复渲染。未写真实账户。下一步接入日历系列规则调整与新建、详情页。

**P6.25 · 空白区域按实际日期新建日程。** 接续 `19296c1`。按月格、摘要实际标题、滚动日程列表和时间线绘图区解析鼠标日期。时间线额外记录 15 分钟粒度的起点。已分离窗口拖动阈值与双击入口。`dotnet run --project tests/Desktop.Tests -c Debug --no-restore` 通过 780 项。下一步扩展用户补充的复杂重复条件，接入日程表单与三个完整窗口，未执行真实写入。

**P6.25 · 待办行、手动排序与统一菜单。** 接续 `7fb78dd`。组件在一级菜单切换中、大和列表，支持选择、展开备注、横向工具栏、清单与空分区操作。手动排序预览插入位置，按可见分组持久化。本机菜单与托盘共用一套模板。`dotnet run --project tests/Desktop.Tests -c Debug --no-restore` 通过 773 项，追加 `--no-build -- --render-reminders` 核看隔离图，`python -I -B -X utf8 tests/ICloud.Tests/Reminders/test_worker.py` 通过 20 项。未写真实账户。下一步按各日历视图解析日期，补完整窗口与预览机交互验证。

**P6.25 · 账户级清单接入和列表操作。** 接续 `884fedb`。新增账户默认接入个人清单，自动跟进新增清单，保留旧隐藏选择和独立的助手权限。新版私人清单增加创建、改名、建空分区与有条件删除。`dotnet run --project tests/Desktop.Tests -c Debug --no-restore` 通过 765 项，`dotnet run --project tests/ICloud.Tests -c Debug --no-restore` 通过 491 项，隔离环境 `python -I -B -X utf8 tests/ICloud.Tests/Reminders/test_worker.py` 通过 19 项。通过经授权的 SSH 读取了三款 Mac 应用的窗口结构和控件尺寸。暂未向真实账户写入。下一步接入菜单、待办行和完整窗口。

**P6.25 · 带提醒日程及单次重复编辑。** 在 `7eaf0a8` 后支持最多三条相对开始时间的显示提醒、地点、网址、行程时间和可核实系列的单次改期与取消。执行 `dotnet run --project tests/ICloud.Tests -c Debug --no-restore`、同命令换用 `tests/Core.Tests` 和 `tests/Desktop.Tests`，分别通过 487、128、755 项。原提醒锁定断言已按新规则改为验证保留。下一步统一新建、详情和空白处入口。未写入真实日程。

**P6.25 · 跨账户移动日程。** 从 `988c11b` 继续。桌面可以在两份已连接的 iCloud 账户间移动普通日程，两边分别验证权限、版本和原件。`dotnet run --project tests/ICloud.Tests -c Debug --no-restore` 通过 472 项，`dotnet build src/Desktop -c Debug --no-restore` 零警告。模拟跨地区、同地区、拒绝、冲突和丢响应，未做真实写入。接下来处理提醒和重复日程。

**P6.24 · 已原位更新至 [79d21fc](https://github.com/EvanStrange27/WindowsCalendar/commit/79d21fc42d514f18739aed68dfc8e9f99980562e) 本机预览。** 运行 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`，单轮验收通过。备份 12 个旧文件，安装后逐项核对全部 503 个文件并正常重启一次。已通过设置为匹配的旧版账户启用独立编辑凭据，复核两个账户的显示、周期读取、指定订阅的单独周期和原有自动化权限。手机已确认原生分区，样本已清理。详见[验收记录](acceptance.md)。正式版仍为 v0.1.3。未验证共享、购物清单与手机闹钟实际响铃。

**P6.24 · 旧版提醒事项与连接页面。** 在 `a5275e6` 后为旧版私人清单接入独立的 CalDAV 条件写入。用本机授权账户的临时记录核对新建、修改、过期版本拒绝、完成、恢复、删除与清理。修正旧版日期尾部累计分钟的解析。两种 iCloud 连接使用同一清单行和账户编号规则，移除连接相互独立。执行 `dotnet run --project tests/ICloud.Tests -c Debug --no-restore`、`dotnet run --project tests/Desktop.Tests -c Debug --no-build` 与 `python -I -B -X utf8 tests/ICloud.Tests/Reminders/test_worker.py`，分别通过 448、755、18 项。另用 `--render-reminders` 检视窗口。本机复核结果见本轮预览记录。

**P6.24 · 待办卡片与 ICS 刷新。** 在 `ac313e0` 后固定四个筛选的位置和颜色，右键空白可选中、大、长。ICS 每本独立设置周期，缺省 24 小时。`dotnet run --project tests/Desktop.Tests -c Debug --no-restore` 通过 735 项，另用 `--render-reminders`、`--render-holidays` 检视隔离渲染。本机指定订阅已单独调为每小时。

**P6.24 · CloudKit 原生分区。** 从 `7f33be8` 继续。右键可创建或选择清单内的原生分区，也可移出。已用获准的临时清单双向验证手机与电脑、实测跨清单移动并清理。执行 `python -I -B -X utf8 tests/ICloud.Tests/Reminders/test_worker.py`、`dotnet run --project tests/Desktop.Tests -c Debug --no-restore`，17 项组件与 684 项隔离桌面检查通过。旧版清单写入与最终预览均已另行验收。

**P6.23 · 已原位更新至 [a7f10e9](https://github.com/EvanStrange27/WindowsCalendar/commit/a7f10e9d2a2040a95a24336a34c884076fd1e00d) 本机预览。** 执行 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`，通过单轮验收并完成备份、替换和正常重启。已在账户模式从设置导入两份本机加密登录，核对新版、旧版清单、四项筛选及首次自动刷新。既有日历、Outlook 和自动化权限保留。详见[验收记录](acceptance.md)。本轮正式版仍为 v0.1.3，提醒事项仅进入开发预览。后续重点是手机端通知、跨清单移动和 Apple 原生分区的兼容性。

**P6.23 · 待办接入 iCloud 提醒事项。** 从 `57ea3f6` 继续，加入新版清单的专用右键菜单、分组详情、子任务和图像上传，旧版及复杂记录只读。分区为本机功能，信息联系人由 iPhone 设置。使用 `dotnet run --project tests/Desktop.Tests -c Debug --no-restore` 通过 681 项隔离检查，另用 `--render-reminders`、`--render-widgets` 导出虚构界面核对图标与布局。13 项组件检查、80 个契约用例、`pwsh -NoProfile -File scripts/Test-Automation.ps1 -ExerciseScope` 通过。在隔离目录由 WPF 表单新建获准的临时记录，重连、修改、完成、软删除后读回并确认清理。本机导入与定时读取均已复核。

**P6.23 · 分地区保存连接。** 从 `abac2fd` 继续，加入设置入口、登录与验证码、逐区导入与忘记、清单选择、三分钟刷新、暂停和隐私清理。只有主程序持有账户状态，按清单另授自动化只读权。执行 `dotnet build src/Desktop --no-restore -c Debug`、`dotnet run --project tests/Desktop.Tests --no-restore -c Debug`，通过 654 项隔离桌面检查。该步骤只涉及连接管理。

**P6.23 · PyiCloud 连接与读写。** 从 `e711430` 继续。执行 `pwsh -NoProfile -File src/ICloud/Reminders/Install.ps1` 安装独立运行时，`python -I -B -X utf8 tests/ICloud.Tests/Reminders/test_worker.py` 13 项离线检查通过，`dotnet build src/ICloud -c Debug --no-restore` 通过。本地隔离 .NET 宿主从两个地区原加密会话导入并各启新进程读回，真实 CloudKit 临时记录验证和清理见[验收](acceptance.md)。已更新预览文件清单、源码归档白名单与许可。该步骤先在隔离目录验证接口。

**P6.23 · 四个待办筛选。** 从 `3e68ed8` 继续。已移除「我的一天」的桌面、Outlook 属性读写及自动化字段。桌面和自动化共用四种筛选，提醒事项与 Outlook 快照分开替换。执行 `pwsh -NoProfile -File contracts/v1/Test-Contracts.ps1`、`dotnet build WindowsCalendar.slnx -c Debug -p:NuGetAudit=false`、核心、Outlook、桌面检查和 `pwsh -NoProfile -File scripts/Test-Automation.ps1 -ExerciseScope` 均通过。该步骤先用虚构来源验证。

**[v0.1.3 已正式发布](https://github.com/EvanStrange27/WindowsCalendar/releases/tag/v0.1.3)**　标签与发布时的 main 指向 [c7b6b77](https://github.com/EvanStrange27/WindowsCalendar/commit/c7b6b775003c5b799031c28eafa596a9da3fe2c9)。累计 P6.19 至 P6.22，新增订阅的代理选项在链接输入区下方。工作区核对后将 main 快进，执行 `git tag -a v0.1.3`、`pwsh -NoProfile -File scripts/New-Release.ps1 -KeyName $keyName` 及单标签推送。GitHub API 上传草稿后核对五件回执及 SHA-256，原样公开。匿名 Latest 已指向该版本。按要求免测，未下载或运行候选验收。已切回工作分支。之后的提醒事项和四种筛选仅进入开发预览。

**P6.22 · 已原位更新并重启到 [745a46e](https://github.com/EvanStrange27/WindowsCalendar/commit/745a46e49d436f65908ee8903ec84dc7a3c6e73d) 预览版。** 新增订阅选择系统代理后预选「由代理解析域名」，旧订阅维持原有选择。指定链接在隔离窗口添加和恢复时均成功。仅对可信代理启用，详见[同步约定](sync-contracts.md)和[验收清单](acceptance.md)。

**P6.21 · 桌面快捷操作。** 待办圆圈、右键快捷选择直接写回。完整表单仍可核对草稿。真实写入只限用户另行明确指定的项目。详见[使用说明](../README.md)和[验收清单](acceptance.md)。

**独立实验 · iCloud 提醒事项只读验证通过。** 见 [PyiCloud 验证工具](https://github.com/EvanStrange27/WindowsCalendar/tree/codex/p0-desktop/probes/icloud-reminders)。新旧两种提醒事项服务各取得可解析的样本，已验证程序退出后从 Windows 加密会话恢复。工具与桌面、CLI、MCP 和发行包隔离。P6.23 起，桌面可在用户选择后导入该工具的本机加密会话。导入不会扩大自动化授权。

**P6.20 · 待办与跨日历移动。** 普通任务可调截止日、提醒和优先级，详情可按需查看单条备注。「我的一天」合并三个日期条件。桌面可明确移动日程或待办，其他字段修改保留为草稿。详见[使用说明](../README.md)和[同步约定](sync-contracts.md)。

**P6.19 · 节假日和订阅** 账户模式打开「设置与布局 → 节假日与 ICS 订阅」。中国大陆和美国放在首行，「更多地区」提供另外 14 个选项。订阅默认关闭，按本机选择读取。可逐本改色，单独设置大陆的节气、休息日与补班日标记。本项已随 v0.1.3 发布。

**用户已要求从本次起每个候选版本在发布前最多验收一轮。** 按[本机发布流程](release.md)生成候选资产，上传草稿后下载一次，执行 `scripts/Test-Release.ps1 -Directory $download -VerifyApps`。不在打包前另跑测试，不重复检查同一候选包或公开下载。日常预览只运行一次 `New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`。

**[v0.1.2 已正式发布](https://github.com/EvanStrange27/WindowsCalendar/releases/tag/v0.1.2)**　累计 P6.13 至 P6.18。标签和发布时的 main 对应 [3f20d07](https://github.com/EvanStrange27/WindowsCalendar/commit/3f20d073024897bea29faa5a1f4b7a82c5ef746f)。匿名 Latest、五件下载资产、从 v0.1.1 升级和本机原位更新已复验。升级前请核对原有修改授权和后台访问范围，见[安装与更新](../README.md)。

**P6.18 已随 v0.1.2 发布。** 所有获得修改授权的可写日历和清单均可通过 `sourceId` 指定新增。权限列表只标记默认日历和默认清单。仅省略来源时使用已授权的默认目标。桌面新建窗口同样可以选目标。P6.20 预览版另有桌面移动入口，自动化编辑仍固定原来源。

在「设置与布局 → 自动化权限」分别开启修改和删除的自动批准，点「应用选择」后保存。旧授权不会自动获得删除权限。多选列表和每个权限组均支持全选和取消全选。

**本机 Codex 已接入账户模式的 `windowscalendar`。** MCP 与 CLI 的工具清单、连接和来源能力一致。P6.20 经用户指定核对一组测试待办，两端返回的日期、提醒和优先级一致。接入步骤见[自动化手册](automation.md)。

iCloud 原名保留。多账户或同一账户的重名日历可用不同显示名逐本勾选。自动化授权按本机来源标识恢复。详见[使用说明](../README.md)和[同步约定](sync-contracts.md)。

应用运行时，iCloud 默认每 2 分钟读取一次，经典 Outlook 每 1 分钟读取一次。关闭来源窗口或设置后，已授权的 CLI 和 MCP 继续访问原范围。暂停、隐私模式、退出或断开后停止共享。

双栏摘要与日程列表只保留同一系列最近一次，支持经典 Outlook 多清单、iCloud 多账户勾选与只读 ICS 订阅。界面入口见[使用说明](../README.md)。用户要求以后每轮开发收尾都要保留配置和数据、更新运行中的本机预览并重启，详见[本机预览流程](release.md)。

**此前的 P6.13 验收**　真实 iCloud 的一组按固定间隔重复的日程已恢复显示，手动刷新和重启后逐次核对与 iCloud 一致。尚未实测手机界面、真实系列的单次改期和取消，详见[验收](acceptance.md)。后续测试仍优先用虚构数据，勿修改已有真实记录。

**[v0.1.1 首次正式发布](https://github.com/EvanStrange27/WindowsCalendar/releases/tag/v0.1.1)**　标签与发布时的 main 指向 `f97fffe`，已核对当时的匿名 Latest 和下载内容。本机 0.1.1 预览版包含后续的重复日程逻辑，核对时请查看完整产品版本与提交号。以后发布使用新版本号，不替换已发布资产。

Windows x64 正式包见[发布流程](release.md)和[验收清单](acceptance.md)。账户模式启动、解除隐私和暂停后自动读取已记住的来源。首次授权需本人在「自动化权限」应用选择，详见[使用说明](../README.md)。演示入口为 `Start-Demo.cmd`，账户入口为 `WindowsCalendar.exe`。本机字体和用户数据与程序分开，桌面和登录启动快捷方式指向当前用户程序目录。下次正常登录时确认自启，另待补齐可控桌面的 D02、D03 和已连接电脑上的 Dot 测试。已完成的两条实机验证见 P0.10。勿重建、清理或继续修改，原授权已用完。

## 📍 进度与证据

| 项目 | 截止本次交接的事实 | 对开发的影响 |
|---|---|---|
| GitHub | 目标为公开仓库 `EvanStrange27/WindowsCalendar`，默认分支 `main` | 公开文件与 Git 历史均要脱敏。进度靠小步提交与推送保存 |
| 桌面基础 | 已审阅 WinMacCalendar 的固定版本及其 MPL-2.0 许可。已引入五个源文件的全部或部分代码 | 优先复用桌面与 CalDAV 部分。先看 [文件清单](github-reuse-assessment.md) |
| Outlook 探针 | 原 .NET Framework 探针通过手机新建与电脑改名。本轮 .NET 10 验证电脑新建、原位改名、完成、恢复，再从手机勾选并在本机复核唯一匹配 | P6.20 已只读核对截止日、提醒、优先级、我的一天及纯文本备注。跨清单、带提醒和删除的真实写入仍待验证 |
| iCloud | 已验证多选读取、唯一可写默认日历、普通日程往返和一组重复日程只读显示 | 复杂例外仍需单独验证。区分服务端读回与手机显示 |
| 桌面与发布 | WinMacCalendar 风格的日历、待办、托盘、桌面层、兼容窗口、加密草稿、逐项编辑和手动检查更新 | Windows x64 正式包自带 .NET 10 桌面运行时。清单签名，EXE 无 Authenticode，手动解压更新。普通应用的写入路径经虚构服务测试 |
| MCP 与 CLI | 80 项契约用例通过。演示区默认 7 项，允许申请修改后 18 项。账户按授权范围可用 1 至 18 项，含仅拉取的刷新 | Codex 已验证隔离演示与本机账户状态，Dot 待验。账户首次仅状态诊断，核对原来源后恢复已保存的助手授权 |
| 开发环境 | 在忽略目录安装了 Windows x64 .NET SDK 10.0.405，已按微软发布元数据复核 SHA-512 | global.json 允许 10.0.4xx 系列更新补丁。可用系统 SDK 或 .tools/dotnet |

### 已定的产品选择

- 日历通过 **iCloud CalDAV**。个人待办可来自经典 Outlook 任务对象或 **iCloud 提醒事项**。后者的 PyiCloud 组件按实际存储方式区分新版私人 CloudKit 和旧版清单。旧版私人清单可另行启用带版本核验的 CalDAV 编辑。无需自建服务器、Microsoft Entra 应用注册、额外手机应用或迁移原数据。
- Windows 桌面面板和托盘属于同一个用户会话。关闭面板后程序继续工作，「退出」才结束本应用。托盘与设置共用一个更新流程。
- 公开 GitHub Releases 供匿名更新。版本在维护者本机打包和校验，禁止使用 GitHub Actions 打包。普通代码推送不触发发布。
- 「任务」仅作为 Outlook 首选候选清单。首次选定目标后按标识保存。示例名称、时区、机器环境均不得写死为用户配置。

## 🧰 开始前的检查

在已有工作副本中运行以下只读命令。新设备先克隆上面的公开仓库。

```powershell
git status -sb
git remote -v
git log -5 --oneline
git ls-remote --symref origin HEAD
dotnet --list-sdks
dotnet --list-runtimes
pwsh -NoProfile -File .\contracts\v1\Test-Contracts.ps1
```

工作区干净且位于 `main` 时先 `git pull --ff-only`。已有开发分支时先检查分支和交接记录，保留未合并进度。若缺 SDK，准备 Windows x64 的 .NET 10 SDK，按实际已安装版本创建 `global.json`，记录补丁升级策略。仅在需要发版时才要求发布工具可用。

## 🛠️ 首轮开发任务

| 编号 | 要交付的东西 | 如何判定完成 |
|---|---|---|
| **P0.1** | 建立 `WindowsCalendar.slnx`、桌面入口、核心逻辑与测试。核对 WinMacCalendar 原始提交、授权与依赖。建立本地构建入口 | 空数据也能启动，`--demo` 完全隔离。记录上游文件来源。还原、编译、无账户测试通过 |
| **P0.2** | 实现单实例、托盘、桌面面板、模拟日程与待办，加入「检查更新」空仓库状态。从 CLI 和 MCP 各查询一次相同的演示日程 | 多次 Win+D 后可操作，普通窗口能覆盖它。两个接口返回同一条记录。托盘恢复位置、重启、退出可验证。未通过桌面模式时明确标记兼容模式 |
| **P0.3** | .NET 10 专用 STA 线程连接已运行的经典 Outlook，列出个人账户的任务文件夹，默认只读。建立字段能力表 | 能区分未运行、未配置、断网、空清单、有数据。读取不会打开收件箱或创建待办。使用新测试项复验原探针结论后才开放对应写入 |
| **P0.4** | 发现 iCloud 日历、筛选多本、绑定目标。先用模拟服务测试响应，再在已授权账户上做单条往返 | 能在手机看到电脑新增的测试日程，手机改期回到桌面仍是同一条。失权、重名或 ETag 冲突都不会错写 |
| **P0.5** | 小结可复用程度、未通过的字段和阻塞原因。核对本地构建样品、提交与远端 | 更新 [验收清单](acceptance.md)。记录实际命令、结果、下一步和远端分支。用 P0 实测结果修订后续估算 |

P0.3 与 P0.4 可以独立推进。SDK、账号或授权不足时分别标注。只使用模拟数据通过的用例保持「待真机」状态。

## 🔁 已执行与下一步

### P0.1 · 建立离线构建和演示面板

- 从 `main` 的 `4629ef8` 快进检查后建立上述分支。执行 `git ls-remote --symref origin HEAD`、`dotnet --list-sdks`、`dotnet --list-runtimes`、`git pull --ff-only`。固定上游与许可核对见 [复用清单](github-reuse-assessment.md)。
- `pwsh -NoProfile -File .\scripts\Build-WindowsCalendar.ps1` 完成离线 restore、build、43 项契约和 8 项 Core 检查。无警告。用 [首页](../README.md) 命令跑演示与无参数空账户模式。勾选只改内存，关闭窗口退出。观察见 [验收证据](acceptance.md)。
- 离线文档用 Node.js 24，在隔离工具目录安装 `marked@17.0.5`，设置 `NODE_PATH` 为对应 node_modules 后运行 `node scripts/Build-Docs.cjs`。未发布版本。

### P0.2 · WinMacCalendar 桌面组件、托盘与演示查询

- 基于已推送的 `c3fdb87`。按用户要求采用 WinMacCalendar 风格，复用七种视图并组合为五种布局。MPL 文件与修改见 [复用清单](github-reuse-assessment.md)。空白处拖动，右键打开设置。任务卡、托盘、单实例、更新检查和共用查询独立实现。
- 构建脚本通过 43 项契约、74 项 Core 检查。启动 `WindowsCalendar.exe --demo`，执行 `pwsh -NoProfile -File scripts/Test-Automation.ps1`。退出后加 `-ExpectUnavailable` 再测。两端分别通过 7 项查询和宿主缺席检查。未注册客户端。
- 本机用 Windows UI Automation 操作演示面板。初版锚点在多次切换后可能低于图标窗口，改按 Explorer 图标宿主实时定位，再用 Shell.Application 的 ToggleDesktop、WindowFromPoint 与普通测试窗连续测 4 轮。详见 [验收](acceptance.md)。完整 D02/D03、真实发布与账号往返待验。
- 托盘与设置共用匿名 GitHub 元数据检查，演示完全离线。默认目录 `%LOCALAPPDATA%\WindowsCalendar\Demo` 与 `User` 分离，仅保存面板偏好、演示勾选。无 SQLite、同步队列和账户写入。

### P0.3 · 经典 Outlook 只读清单与本机发现

- 从已推送的 `ff778a2` 继续。在专用 STA 上枚举 Exchange 任务目录，按选择复核存储与文件夹标识。默认连接已运行对象，关闭选择器取消读取，退出不关闭 Outlook。根目录、默认任务目录及其任务子树可见。限制 1,000 个目录、20 层和 500 个条目，截断有提示。
- 执行 `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1`。另在用户要求下用 `dotnet run --project tests/OutlookTasks.Tests -- --probe` 区分未运行和未注册。实际启动经典 Outlook 任务视图后常规 ROT 查询未成功，显式允许 COM 激活后可读。在仅有一张默认「任务」的已核对环境另测 `--probe --activate --read-default`。此命令会访问真实任务，常规构建不运行。窗口中选择同一目标，复核只读标记和 CLI 拒绝。详见 [验收](acceptance.md)。
- 新版 Outlook、分派、重复、任务备注和提醒不在本轮可读范围内。未发起写入、未重新验收手机。下一步先使用获准的独立临时记录验证 O01。

### P0.4 · iCloud 日历发现与多选只读

- 从已推送的 `fcecf3a` 继续。无参数启动，设置中选择 iCloud。凭据只在本机输入，不保存到磁盘。窗口关闭即释放客户端。按账户和集合地址绑定，默认候选与显示选择分离。正式程序只发送 PROPFIND、REPORT。模拟写探针仅在测试项目内。
- 执行 `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1`，通过 43 项契约、79 项核心、25 项 Outlook 和 73 项 iCloud 检查。真机启动选择窗口验证空输入。另用 `curl.exe -X PROPFIND` 对两区入口发匿名 Depth 0 的 current-user-principal 请求，均返回 401。普通模式从设置检查 GitHub 版本得到「暂无可安装版本」。
- 待本人在本地窗口使用专用密码发现并选择测试日历。真实写入仍须单独确认目标和临时条目。限制及验证见 [验收](acceptance.md)。

### P0.5 · 本地预览包与 Codex 实测

- 从已推送的 `e59de0f` 执行 `pwsh -NoProfile -File scripts/New-Preview.ps1`。在 Windows x64 完成 Release 编译、离线检查和目录发布。产物位于 Git 忽略的 `artifacts/preview-*/`，ZIP、校验摘要与展开目录分开。无标签、Actions、Release 或应用内安装。复现见 [本地打包](release.md)。
- 解压后运行 `Start-Demo.cmd`，执行 `pwsh -NoProfile -File scripts/Test-Automation.ps1 -PreviewDirectory <解压目录>`。七项查询与契约验证通过。用临时 CODEX_HOME 启动本机 Codex app-server，发现 7 项且查询成功，已整理为 `node scripts/Test-Codex.mjs <解压目录>`。另执行 `node scripts/Test-Codex.mjs` 复核 Debug 版本。未修改日常 Codex 配置，未代替 Dot 验收。
- 复看样品后修复大字日期笔画交叠处的缺口，避免演示与账户两个桌面实例同时重排彼此的层级。重新编译并启动验证。交付样品已从下方列出的干净提交重建并复测。
- 风险集中在授权后的真实写入、跨设备身份、时区和恢复。P1 优先做可回滚的加密缓存、队列与统一操作流水。桌面层和托盘继续按 D01–D04 补测，未验项目保持打开。后续估算见 [方案](development-plan.md)。

### P0.5 · 交付样品核对

- 当前开发分支 `codex/p0-desktop`。样品源码 [25e64be](https://github.com/EvanStrange27/WindowsCalendar/commit/25e64be704dfd264030cf699a46fb996a8da616f) 已推送，`git ls-remote` 与本地 HEAD 当时一致。此后的交接文档提交不改变样品代码。
- 干净工作区重跑 `pwsh -NoProfile -File scripts/New-Preview.ps1`，确认 DLL 信息版本含完整提交号。使用 `Expand-Archive` 解压到新的目录，从 `Start-Demo.cmd` 启动，核对进程实际路径。再用上方两条带解压目录的测试命令，七项双端检查与三次真实 Codex 工具调用通过。ZIP 摘要见 [验收清单](acceptance.md)。本地样品未上传。
- 真实任务和日程都未写入，未收到指定范围前不得操作。Dot、完整 D02/D03 与正式发布未验。

### P0.6 · iCloud 真机读取和自动化隔离

- 从已推送的 `7d6ce99` 继续。用户在本机已打开的账户实例中登录并选择日历。使用 Windows UI Automation 核对成功提示、勾选和默认确认状态，再次调用「读取所选日程」，复核同一进程的设置状态。两次汇总一致，仍有资源跳过。测试保留本次连接，未读取密码或导出账户内容。
- 使用 `pwsh -NoProfile -File scripts/Test-Automation.ps1 -PreviewDirectory <解压目录> -ExpectAccountLocked` 验证已登录桌面拒绝自动化读取。去掉末尾开关重跑七项演示查询。两种模式的 CLI、MCP 均通过。默认测试仍只访问演示实例。
- 后续需区分跳过原因和未覆盖日期，并验证缩小所选范围后刷新失败时能移除旧日程。C01–C04 仍需另行验证。确认默认选项仅用于本次连接，不能作为真实写入授权。

### P0.7 · 日程可见范围与跳过原因

- 从 `aa8a9d0` 继续。重新连接、改变勾选范围或读取失败会清除桌面日程。日期详情区分超范围和部分读取。默认日历绑定失效会提示重新确认，可独立读取仍有效的可见日历。保留只读模式。
- 执行 `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release`，零警告、零错误。43 项契约、88 项核心、25 项 Outlook、82 项 iCloud 和 18 项 WPF 检查通过。新增 WPF 测试使用内存服务与虚构数据，默认构建不访问账户。
- 旧窗口的跳过总数无法追溯具体原因。保留已有连接，未用新版本重新登录。新包需下次连接后再验证分类显示。内存中的随机展示标识不能用作远端事件标识。

### P0.7 · 本机预览包复验

- 在已推送的干净提交 [c7a18c2](https://github.com/EvanStrange27/WindowsCalendar/commit/c7a18c2659e65bfb2149b17a63c9892e2aa43091) 上执行 `pwsh -NoProfile -File scripts/New-Preview.ps1`。以 `Get-FileHash`、`Expand-Archive` 和程序集信息版本复核产物。把解压的四个桌面程序集与 Release 测试宿主放进独立目录，用 `dotnet Desktop.Tests.dll` 运行，18 项通过。测试文件不进包。
- 执行 P0.6 的两条 CLI 与 MCP 验证命令及 `node scripts/Test-Codex.mjs <解压目录>`。新包的自动化程序分别连到原先运行的账户和演示实例，账户隔离与演示读均通过。没有重启当前已登录的窗口。后续用新包登录复验跳过原因和日期详情。

### P0.8 · 受限 Outlook 实机验证

- 从 `f7769a2` 继续。用户仅同意在已核对的两个目标各新增并修改一条临时记录。授权不扩展到其他记录、测试轮次、删除或正式账户自动化。测试回执由当前 Windows 用户的 DPAPI 保护，留在用户的本机应用数据目录。不得清除回执后重跑创建，不在仓库记录编号或标识。
- 执行 `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release`，无警告或错误，共 269 项通过。独立 `tests/AccountChecks` 无参数仅使用临时目录和虚构数据。已在本机执行 `AccountChecks.exe --outlook prepare`，将本机返回的编号依次用于 `--outlook create|rename|complete|reopen|inspect <编号>`，各阶段均核对原条目成功。详情见 [验收](acceptance.md)。
- 只用 `--outlook inspect <编号>` 继续观察手机完成状态。旧版 iCloud 窗口仅能读，不能把登录凭据搬到新程序。待通过本机专用窗口验证原生 CalDAV 写入。

### P0.9 · iCloud 单条往返验证窗口

- 从 `47f2309` 继续。在 `tests/AccountChecks` 增加独立 WPF 窗口与受限原生 CalDAV 验证。运行 `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release`，零警告和错误，294 项隔离检查通过，其中 38 项覆盖两路受限验收程序。没有改变已发布的接口，测试程序不打入预览包。
- 在本机用独立构建运行 `AccountChecks.exe --icloud`，等待本人在新窗口输入凭据。旧版只读窗口没有可移交的登录。外部日历连接的发现结果也不完整，未借用该连接写入。当前已部署窗口和提交代码的区别仅在测试注入与隔离用例。
- 核对唯一「工作」后只创建一条，等待手机改期并按原路径和 UID 检查，再基于最新服务器版本补测试地点。任何不确定提交都先只读核对。授权只覆盖既定两条，禁止删除、重建或改用同名目标。此步骤与 P1 可分开推进。

### P1.1 · SQLite、用户范围保护和恢复点

- 从 `8acb07a` 继续。首次运行 `pwsh -NoProfile -File scripts/Prepare-Packages.ps1 -Download` 准备微软数据提供程序和 SQLitePCLRaw。三个源包已在本机执行 `dotnet nuget verify --all`，证书吊销检查使用离线模式。版本和摘要已固定，默认构建仅读本机源，无需改动系统网络配置。
- 单独从空缓存执行 `dotnet restore tests/Storage.Tests --force --no-cache --locked-mode --source <离线目录> --packages <新目录>`，再执行 `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release`。无警告或错误，共 309 项通过。详见 [存储与恢复](sync-contracts.md)。
- 存储层未接触真实数据。下一步在核心层接入事务队列、重启核对和桌面草稿。单条真机验证独立进行。

### P1.2 · 工作副本与操作流水

- 从 `1d2f5ae` 继续。在核心层实现草稿、版本校验、操作幂等、撤销删除、按来源取件和未知结果隔离。写入前持久化状态，明确未发出才可延迟重试。调用方仍需负责原账户定位、外部版本核对与权限判断。
- 执行 `dotnet run --project tests/Storage.Tests --no-restore` 和 `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release`，44 项存储及队列检查通过，全套 338 项通过，零警告或错误。使用隔离子进程在提交中退出，重启后没有重发。未执行任何真实删除。
- 下一步接入桌面本地编辑、自动保存草稿和状态反馈。持续保留账户隔离。尚未自动投递远端或处理三方冲突。

### P0.10 · .NET 10 手机往返核验

- 在 P1.2 后补验。仅沿用 P0.8 的原任务和 P0.9 的单个日程回执。用户确认已在手机操作，执行 `AccountChecks.exe --outlook inspect <编号>` 两次均为同一对象、唯一匹配、已改名、已完成且外部状态发生变化。
- 用 `AccountChecks.exe --icloud` 连接，核对后创建一次。手机改期后首次检查被结构保护拦下。用 `dotnet run --project tests/AccountChecks --no-restore` 验证提醒、时区定义、真实重复与原件保留等 41 项。用 `dotnet publish tests/AccountChecks -c Debug --no-restore -o <本机隔离目录>` 重开同一回执，只读核对新时间，再按最新 ETag 修改地点一次。服务器返回原标识、新时间及地点。关闭验证窗口。
- 桌面原会话在创建前后及改期后刷新同一选择，汇总符合预期。未新增其他条目，未删除。手机最终地点显示与其他清单仍待确认。下一步继续 P1 本机编辑，禁止将本次授权沿用到以后。

### P1.3 · 离线编辑器

- 从 `4d5d28c` 继续。接通演示区的加密 SQLite 工作副本和本机队列。托盘、月历、待办标题与设置可以进入编辑，圆圈勾选独立。日期筛选、搜索、全天、起止时间、地点、截止日期、备注、草稿及删除撤销已实现。账户和外部写入保持关闭。
- 执行 `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release`，无警告和错误，共 368 项。用独立演示会话运行 `WindowsCalendar.exe --demo --settings`，窗口操作见验收。另运行 `pwsh -NoProfile -File scripts/Test-Automation.ps1`、`node scripts/Test-Codex.mjs`，退出后用 `-ExpectUnavailable` 核对离线错误。
- 本机用 `pwsh -NoProfile -File scripts/New-Preview.ps1` 初验依赖校验、许可复制和 ZIP。推送后需从干净提交重新构建并检验解压件。下一步补三方比较及并发冲突的恢复。此阶段尚无后台同步和自动化写入。

### P1.3.1 · 消除打开即保存的问题

- 用 `scripts/New-Preview.ps1` 从干净的 `33dec36` 生成 ZIP，校验 22 个文件、版本与摘要。解压后 33 项窗口检查、`scripts/Test-Automation.ps1 -PreviewDirectory <解压目录>`、同命令加 `-ExpectAccountLocked`、`node scripts/Test-Codex.mjs <解压目录>` 通过。
- 实际解压件激活日期模板时偶尔出现重复草稿。改为只监听编辑字段，并判断净变化。运行 `dotnet run --project tests/Desktop.Tests --no-restore`，36 项通过，另走实际窗口复验。退出时若无效输入阻塞保存，会显示编辑器或隐私提示。后续用本提交重打包。

### P1.4 · 三方比较与冲突选择

- 先从 `582c597` 运行 `scripts/New-Preview.ps1`，371 项离线检查通过。22 个文件解压后核对版本和 SHA-256，并执行 36 项 WPF、CLI 和 MCP 双端演示及账户隔离、Codex 临时配置复测。重启演示后草稿和日程各保留一份。
- 加入可复用的三方比较、原子另存和并排核对窗口。桌面勾选改为监听值，修正辅助功能只切换外观的问题。运行 `dotnet run --project tests/Core.Tests --no-restore`、`tests/Storage.Tests`、`tests/Desktop.Tests` 及 `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release`，共 402 项通过，零警告或错误。
- 用独立演示会话从桌面和编辑器并发操作，再用 `wcal task list --demo --input - --json` 复核，结果见验收。后续将外部标识、完整性和来源绑定接入相同逻辑。已有七项只读接口没有获得写权限。

### P2.1 · 明确选定的来源与完整快照

- 从 `752afdd` 继续。已把 Outlook 来源绑定、版本读取和稳定本机投影接入选择窗口。默认仍是临时只读，选择加密保存并完整读取后才写本机账户库。真实账户数据库与演示隔离，重启不复用授权。账户和清单仅按标识绑定。
- 执行 `dotnet restore WindowsCalendar.slnx -p:NuGetAudit=false`、`dotnet run --project tests/OutlookTasks.Tests --no-restore`、桌面及存储测试、`pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release`。共 440 项通过，零警告或错误。全部使用隔离样例。
- 下一步实现 STA 写入和读回。保持现有复杂任务只读，重试时区分未发出与结果不明。尚未实测用户清单持久化或普通应用投递。

### P2.2 · 普通 Outlook 任务的写后核对

- 从 `b2d4da9` 继续。只有指定来源下的确切请求才可领取。原位编辑只改变显式字段，保存后按物理标识重新读取，回执与基线在同一事务推进。冲突可还原成草稿。原任务在结果不明后可以通过新快照核对，新增不会用标题猜测身份。
- 执行 `dotnet run --project tests/OutlookTasks.Tests --no-restore`、`dotnet run --project tests/Storage.Tests --no-restore` 和 `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release`。477 项通过，零警告或错误。未操作真实账户。
- 下一步从任务选择器进入本次清单的编辑器，逐笔确认后提交，明确报告本机、Outlook 缓存、待核对和冲突。

### P2.3 · Outlook 桌面确认与核对

- 从 `3f4a736` 继续。选择器在勾选本机保存并通过完整在线读取后可进入普通任务编辑器。默认浏览和面板不能直接写入。仅原清单的无日期、无提醒、未分派普通任务开放新增、改名、完成、恢复。新增必须未完成，保存前要求单条确认。选择器每分钟核对默认关闭。
- 执行 `dotnet run --project tests/Desktop.Tests --no-restore` 和 `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release`。492 项离线检查通过，零警告或错误。桌面测试连接内存对象，不使用个人账户。
- 后续补 iCloud 资源标识、原件和条件写入。账户自动化、Dot、复杂日期、备注、真实应用写入和长时间联合验收仍未关闭。

### P3.1 · iCloud 完整原件与版本比对

- 从 `bec57cc` 继续。为复用核心字段模型将 iCloud 项目及测试统一为 net10.0-windows。普通浏览不保留原件，显式跟踪才建立本会话的受限资源缓存，按日历、href、UID 和 ETag 核对。处理跨日、全天和原命名时区，改写时保留未知行与折行。
- 执行 `dotnet restore WindowsCalendar.slnx -p:NuGetAudit=false`、`dotnet run --project tests/ICloud.Tests --no-restore`、`pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release`。522 项通过，零警告或错误。没有使用账户。
- 后续接入强版本条件、读回与桌面确认。尚未实现 sync-token、重复展开、提醒写入和复杂事件编辑。

### P3.2 · iCloud 条件写入与读回

- 从 `a714f47` 继续。每次保存前重新发现和核对原账户、日历、可见性与权限。新建沿用操作标识，编辑按原资源和 UID。服务器响应后只读核对，禁止无条件覆盖或跨地址重试。
- 运行 `dotnet run --project tests/ICloud.Tests --no-restore` 和 `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release`。546 项通过，零警告或错误，全部使用模拟服务。未使用真实账号。
- 下一步连接 iCloud 的确认入口、断线核对和可选保留原件。真实应用提交、复杂事件、增量令牌仍待验。

### P3.3 · iCloud 桌面编辑与二次核对

- 从 `12f9c46` 接入选择窗口、加密快照、两分钟可选核对和普通日程编辑器。两路共用可滚动的写入核对窗口，默认不确认。增加日历名称复核，重新打开时仅用原路径、UID 和完整字段认领创建回执。
- 执行 `dotnet run --project tests/Desktop.Tests --no-restore`、`pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release`。通过 85 项 WPF、137 项 iCloud，共 566 项检查。运行 `node scripts/Build-Docs.cjs` 更新离线版。
- 只测试虚构来源。尚未验证真实桌面写入、复杂日程显示和长期轮询。下一步补齐只读重复日程和自动化授权。

### P3.4 · 重复日程只读显示

- 从 `c6e9d10` 继续。已运行 `pwsh -NoProfile -File scripts/New-Preview.ps1`，核对 P3.3 包的 SHA-256、版本和 22 个文件，解压后加载包内程序集复验 85 个 WPF 场景。独立会话启动包内演示，核对草稿和视图。运行 `scripts/Test-Automation.ps1 -PreviewDirectory` 与 `node scripts/Test-Codex.mjs` 通过七个只读工具及 Codex 查询。
- 重复系列现在只向所选日历请求有界展开，匹配原路径、版本、系列标识和原发生时间。`dotnet run --project tests/ICloud.Tests --no-restore` 和 `dotnet run --project tests/Desktop.Tests --no-restore` 先复现遗漏和无说明，再运行 `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release`，共 583 项通过。`node scripts/Build-Docs.cjs` 更新离线版。
- 未实测 iCloud 服务器是否支持展开。下一步为 P4。

### P4.1 · 演示区全量 CLI、MCP 与本机审批

- 从 `17cb6c4` 开始，先加入授权工具列表、模式、演示专属 localSaved 和禁止伪造手机状态的样例。执行 `pwsh -NoProfile -File contracts/v1/Test-Contracts.ps1` 通过 45 项，随后接入共享预览、桌面逐条审批、持久回执和工具发现。工具自动化验证仅控制脚本创建的独立演示窗口。
- `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 共 614 项。`pwsh -NoProfile -File scripts/Test-Automation.ps1 -Configuration Release -ExerciseDemoApprovals -ExerciseCodex` 通过 18 项双端测试和单独注册的本机 Codex 客户端申请、核对及重试。另在未启动的新演示会话运行 `-ExpectUnavailable` 通过。`node scripts/Build-Docs.cjs` 已更新。
- 尚未验证 Dot 发起任务。普通账户自动化仍关闭，下一步按已核对来源开展隔离测试。

### P4.2 · 按来源和字段授权查询

- 从 `a929cca` 继续。P4.1 在本机打包，核对 22 个文件、摘要和版本，解压后运行 89 项 WPF 检查和全部 18 个工具、Codex 审批复验。当前会话无可用于实际发起任务的 Dot 入口，未代为开通电脑权限。
- 先运行 `pwsh -NoProfile -File contracts/v1/Test-Contracts.ps1` 验证新增的快照警告样例。`dotnet run --project tests/Core.Tests --no-restore` 和 `dotnet run --project tests/Desktop.Tests --no-restore` 核对来源、字段与界面。`pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 共 637 项通过。`scripts/Test-Automation.ps1 -Configuration Release` 分别追加 `-ExerciseScope` 和 `-ExerciseDemoApprovals -ExerciseCodex`，都通过。`node scripts/Build-Docs.cjs` 更新离线版。
- 新权限和字段测试没有连接实际账户，未改用户的 MCP 注册。下一步按同一套来源检查接入提交和回执。

### P4.3 · 账户逐条审批、严格版本与双端回执

- 从 `6c8a94f` 继续。账户可按来源单独授权申请修改。桌面批准后先重读，再经同一编辑会话、变更队列和原来源客户端派发。检查审批前、读取中和写入前的变化。取消权限即撤销待批申请，编号与回执受原来源授权约束。
- 先运行 `pwsh -NoProfile -File contracts/v1/Test-Contracts.ps1`，47 项通过。`dotnet run --project tests/Desktop.Tests --no-restore` 验证备注控制字符用例先失败，修复后 118 项通过。`pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 零警告零错误，共 664 项通过。`pwsh -NoProfile -File scripts/Test-Automation.ps1 -Configuration Release -ExerciseScope` 和同脚本 `-ExerciseDemoApprovals -ExerciseCodex` 分别完成模拟账户双端与隔离演示及 Codex。`node scripts/Build-Docs.cjs` 重建阅读版。
- 普通应用写入使用虚构服务，未新增账户操作。尚未开放账户删除，未验证 Dot 实际调用、真实服务在审批时变更或新包实机写入。

### P4.4 · 刷新授权范围，区分受理和完成

- 接续 `dfeeafe`。`sync_refresh` 只拉取授权范围。按来源限制频率，合并进行中的同范围请求，撤权中止后续读取。失败且仍有旧快照时报告 `refreshFailed`，丢失来源立即移除权限。共享只读日历也能单独读取。
- `pwsh -NoProfile -File contracts/v1/Test-Contracts.ps1` 49 项。`dotnet run --project tests/Core.Tests --no-restore` 126 项。`dotnet run --project tests/Desktop.Tests --no-restore` 先发现只读共享日历刷新被错误拦截，修复后 120 项。`pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 共 676 项，零警告零错误。`pwsh -NoProfile -File scripts/Test-Automation.ps1 -Configuration Release -ExerciseScope` 通过。`node scripts/Build-Docs.cjs` 更新离线版。
- 本阶段仅用虚构来源。尚未做真实账户的助手刷新、断网或限流恢复联合测试。

### P4.5 · 桌面最近操作、重启回执与隐私

- 从 `d4f88a0` 继续。回执增加本机申请时间和动作类型，状态从同一操作计算。托盘、设置提供独立最近操作窗口，可回到逐项批准，重启与撤权后只在本机查看脱敏结果。旧回执缺失的字段不推测。
- `dotnet run --project tests/Storage.Tests --no-restore` 先验证缺少最近操作，再实现并通过 133 项。`dotnet run --project tests/Desktop.Tests --no-restore` 122 项。`pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 共 681 项，零警告零错误。随后补上 20 条边界并运行 `dotnet run --project tests/Storage.Tests --no-restore -c Release`，134 项通过。
- `pwsh -NoProfile -File scripts/Test-Automation.ps1 -Configuration Release -ExerciseDemoApprovals -ExerciseCodex` 首次用旧窗口对象判断关闭产生误报，改查该测试进程当前顶层窗口后通过。另跑 `-ExerciseScope` 通过。`node scripts/Build-Docs.cjs` 刷新离线版。没有实机账户读写或 Dot 测试。

### P4.6 · 账户面板快捷编辑和状态预览

- 在干净的 `b816636` 执行 `pwsh -NoProfile -File scripts/New-Preview.ps1`，682 项通过。`Get-FileHash` 与 `Expand-Archive` 核对 533009 字节、22 文件、程序集提交号和 SHA-256。使用解压后的程序通过 122 项 WPF 检查及 `scripts/Test-Automation.ps1 -Configuration Release -PreviewDirectory <解压目录>` 的 `-ExerciseDemoApprovals -ExerciseCodex` 与 `-ExerciseScope` 两组运行时验证。此记录只对应 P4.5。
- 为已跟踪的来源增加桌面编辑入口和托盘新建。只使用已核对的来源会话，待办勾选按原 ID 和版本进入预览。部分日期提示缺口，切换默认日历时撤销原会话授权。
- `dotnet run --project tests/Desktop.Tests --no-restore` 首次发现演示恢复操作被拦截，修复后 134 项通过。`pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 694 项通过，零警告零错误。`scripts/Test-Automation.ps1 -Configuration Release` 两组运行时验证通过。`node scripts/Build-Docs.cjs` 重建阅读版。尚未用真实账户操作这些快捷入口。

### P6.1 · 单实例、权限、暂停与草稿跨进程恢复

- 从 `e723b6d` 继续。设置与托盘同步暂停和锁定位置，系统结束会话时尝试刷新未保存的草稿。新增 `-ExerciseLifecycle`，独立演示会话通过原进程的子进程和精确可执行路径识别重启实例。
- `dotnet run --project tests/Desktop.Tests --no-restore` 137 项通过。`pwsh -NoProfile -File scripts/Test-Automation.ps1 -ExerciseLifecycle` 首次未取得替换进程的退出码，改为提前保留句柄后通过。`pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 共 697 项，零警告零错误。`scripts/Test-Automation.ps1 -Configuration Release -ExerciseDemoApprovals -ExerciseCodex -ExerciseLifecycle` 及同脚本 `-ExerciseScope` 均通过。`node scripts/Build-Docs.cjs` 更新离线版。
- 未重启 Explorer、注销、调整显示器或触碰用户的 Outlook 和 iCloud。尚无物理多屏、长时休眠或 Dot 端到端证据。

### P6.2 · 面板不透明度、点击穿透和托盘恢复

- 接续 `c521eb7`。面板缩放与不透明度分别设置，锁定位置与穿透分开。原生样式仅改本应用分层窗口，开启前检查托盘状态。异常时撤销穿透并提供管理窗口，重置恢复点击和默认不透明度。更新复用声明。
- `dotnet run --project tests/Desktop.Tests --no-restore` 从缺少窗口样式方法到 143 项通过。`pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 共 703 项通过，零警告零错误。`pwsh -NoProfile -File scripts/Test-Automation.ps1 -Configuration Release -ExerciseLifecycle` 通过。`node scripts/Build-Docs.cjs` 重建离线版。未实际重启 Explorer 或点击其他应用。

### P6.3 · 五种布局的深浅色渲染和时间刻度修正

- 从 `55fbb21` 继续。测试用当天虚构日程离屏绘制实际控件，默认只查布局和像素。`dotnet run --project tests/Desktop.Tests --no-restore -- --render-widgets` 另存两倍分辨率预览，输出目录已忽略。查看后发现整点红线遮住时标，新增用例证实后移动起点。四栏下方补齐月历、日期与待办。沿用上游分栏规则，设置文案不再承诺固定天数。只改变卡片背景的透明度。
- `dotnet run --project tests/Desktop.Tests --no-restore` 168 项。`pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 共 728 项通过，零警告零错误。`scripts/Test-Automation.ps1 -Configuration Release -ExerciseLifecycle` 通过。`node scripts/Build-Docs.cjs` 生成离线版。未提交任何图片或设备内容。

### P5.1 · 打包后原地复验桌面、CLI、MCP 与 Codex

- 从 `802d013` 继续。`scripts/New-Preview.ps1 -VerifyApps` 直接复验本次本机产物，`-VerifyCodex` 同时验证独立 Codex 客户端。对本次生成的摘要和白名单逐项校验，在新目录解压并复核八个自有 EXE / DLL 的完整构建身份。默认运行不启动桌面实例。
- 先在该干净提交运行 `scripts/New-Preview.ps1`，再从未识别参数的失败开始增加复验入口。`scripts/New-Preview.ps1 -VerifyApps -VerifyCodex` 完整运行通过。728 项离线检查，包内 168 项 WPF，真实的 CLI、MCP、隔离 Codex 演示审批、重启与模拟来源。`node scripts/Build-Docs.cjs` 重建离线版。
- 这是本机开发样品，运行文件的构建标识为 `802d013`。输入仅使用虚构数据。没有创建标签、发布、上传或修改真实账户。

### P5.2 · 离线验签、压缩包约束与候选暂存

- 从 `99a75d4` 继续。新增不依赖账户组件的 Updater 及离线测试。先校验清单原始字节，再检查仓库、元数据、版本与摘要，受限解压到新目录并检查 PE 架构和提交。`scripts/PreviewChecks.ps1` 在桌面离线检查后使用临时测试信任做本机 ZIP 验证。
- `dotnet restore tests/Updater.Tests -p:NuGetAudit=false`，`dotnet run --project tests/Updater.Tests --no-restore` 从缺少校验器开始，最终 57 项。`pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 共 785 项通过，零警告零错误。`dotnet run -c Release --project tests/Updater.Tests --no-build --no-restore -- --local-proof <本机ZIP> <打包摘要> <完整提交> <应用版本>` 在 P5.1 本机包上另通过 5 项。`node scripts/Build-Docs.cjs` 刷新离线版。
- 测试密钥只在内存中生成。未设置生产信任、未签署或上传任何包、未下载或替换现有应用。

### P5.3 · 版本和数据配对恢复

- 从 `a9558fc` 继续。新增升级独占锁、试运行指针和故障恢复逻辑，独立测试项目复用现有加密存储。在有草稿和发送中操作的临时数据库制作在线备份，模拟迁移及进程中断。
- `dotnet restore tests/Updater.Tests -p:NuGetAudit=false`，`dotnet run --project tests/Updater.Tests --no-restore` 从缺少类型开始，修正夹具来源和 Windows 占用错误后通过 83 项。`pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 通过 811 项，零警告零错误。用 P5.1 本机包执行 `dotnet run -c Release --project tests/Updater.Tests --no-build --no-restore -- --local-proof <本机ZIP> <打包摘要> <完整提交> <应用版本>` 另通过 7 项。`node scripts/Build-Docs.cjs` 更新离线版。
- 未切换任何在用程序、数据或启动配置。下一步核对从实际解压路径接入 Codex 的行为，补齐包内 Dot 接入说明。

### P4.7 · 从预览包接入 Codex 与 Dot

- 从 `ee005fd` 继续。设置中加入按当前模式显示的「连接 Codex 与 Dot」。可复制命令、参数和核对连接的指令，仅在用户按下复制时访问剪贴板。缺程序不回退到其他路径，暂停和隐私时关闭说明。打包增加独立的 `Assistants.txt`。
- `dotnet run --project tests/Desktop.Tests -c Release --no-restore` 从缺少窗口开始，最终 179 项通过。`scripts/New-Preview.ps1 -VerifyApps -VerifyCodex` 在本阶段工作树验证 822 项离线检查、23 个包内文件、179 项包内 WPF、7 项更新演练、18 个演示工具和隔离 Codex 注册、路径、审批、重试与移除。首次界面测试把从属窗口当成了顶层窗口。修复测试查找后从同一解压目录运行 `scripts/Test-Automation.ps1 -Configuration Release -PreviewDirectory <本轮解压目录>` 分别传 `-ExerciseLifecycle` 和 `-ExerciseScope`，全部通过。`node scripts/Build-Docs.cjs` 刷新离线版。
- 暂存测试包仅用于验证。正式交接前从干净提交再打包。没有修改用户的 Codex 或 Dot 配置，没有向 Dot 发送内容。

### P3.5 · 单次提醒只读显示与复杂日程保护

- 从 `73c8fe8` 继续。先修改 v1 工具说明、结果和样例，`pwsh -NoProfile -File .\contracts\v1\Test-Contracts.ps1` 通过 53 项。保持原可选字段，区分提前分钟、原件无提醒和无法确认三种情况。补齐非跟踪读取、原件保护、加密工作区、桌面提示与双端详情。
- `dotnet run -c Release --project tests/ICloud.Tests --no-restore` 从缺少数据属性到 191 项通过。`dotnet run --project tests/Desktop.Tests -c Release --no-restore` 首次缺少界面字段。补齐后 `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 通过 869 项（含 184 项 WPF），零警告零错误。`pwsh -NoProfile -File scripts/Test-Automation.ps1 -Configuration Release -ExerciseScope` 通过双端测试。`node scripts/Build-Docs.cjs` 刷新离线版。
- 仅用虚构记录和临时目录，未发送或设置提醒、未修改账户。仍需在单独授权和限定的用例中验证真实设备提醒显示。

### P6.4 · 桌面换屏与 DPI 恢复

- 从 `1af3cbb` 干净提交运行 `scripts/New-Preview.ps1 -VerifyApps -VerifyCodex`。共 869 项检查，实际 ZIP 内 23 文件、184 项 WPF、7 项更新演练、演示与虚构来源双端、接入窗口、重启和隔离 Codex 全部通过。`dotnet run -c Release --no-build --project tests/Desktop.Tests -- --render-widgets` 复看虚构内容的浅色与深色组件。
- 捕获拖动后的真实窗口矩形，按工作区内最大覆盖面积和逻辑间距保存位置。旧绝对坐标首次使用时迁移。显示变化、唤醒和解锁时重新适配。`dotnet run --project tests/Desktop.Tests -c Release --no-restore` 从缺少位置模型开始，按 WFO0003 将清单设置改为启动前的 Windows Forms API，最终 228 项通过。
- `pwsh -NoProfile -File scripts/Test-Automation.ps1 -Configuration Release -ExerciseLifecycle` 首次启动及重启后都实际核对窗口的 PerMonitorV2 模式。`pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 共 913 项通过，零警告零错误。`node scripts/Build-Docs.cjs` 更新离线版。没有切换显示器、锁屏、休眠或重启资源管理器。

### P5.4 · 自带运行时的 Windows x64 预览

- 从 `643b0ad` 继续。`dotnet restore` 用虚构项目确定 win-x64 需要的运行时包，在隔离目录以 `dotnet nuget verify --all` 核对 3 个微软包签名，固定 SHA-512。`scripts/Prepare-Packages.ps1 -Runtime` 仅校验额外包源。首次 `scripts/New-Preview.ps1 -SelfContained` 未识别此选项。两次 `dotnet publish -r win-x64 --self-contained true` 实验发现独立发布的 CLI 和桌面有三个同名文件不一致，统一框架后 469 个公共文件全部相同。
- 从两份运行时清单复核 468 个文件和 3 份许可、声明。对 `Assert-PublishedRuntime` 在内存故意变更摘要和版本均被拒绝。`pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex` 通过工作树制包测试。913 项离线检查，494 个文件，228 项包内 WPF，7 项更新演练，演示和模拟账户双端、重启和隔离 Codex 通过。`node scripts/Build-Docs.cjs` 重建离线版。
- 通过上次提交的工作树测试包验证发布流程。未上传、打标签或替换用户应用。交接前须从新提交重建本机包。

### P6.5 · 首次打开时的日历和任务清单入口

- 从 `e6414d6` 继续。新增两种原生矢量图形及连接提示，按读取状态分别切换。用户点击后才转到对应选择窗口。隐私或暂停时隐藏，失效入口同样拒绝触发。修正只读详情中遗漏的日程提醒。
- `dotnet run --project tests/Desktop.Tests -c Release --no-restore` 从缺少入口开始，修正布局方法重名后通过 245 项。`dotnet run -c Release --no-build --project tests/Desktop.Tests -- --render-widgets` 离屏渲染虚构数据面板和未连接的浅色、深色界面。`pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 共 930 项通过，零警告零错误。`node scripts/Build-Docs.cjs` 刷新离线版。
- 不保存截图到仓库，不使用真实连接或附件。下一步核对 Outlook 提醒时刻在桌面和授权接口的显示。

### P2.4 · Outlook 截止日和提醒时刻

- 从 `60fb8b9` 继续。先更新 v1 工具、结果和样例。`pwsh -NoProfile -File .\contracts\v1\Test-Contracts.ps1` 通过 56 项。日期筛选仍以截止日为准，提醒时刻可单独存在，区分关闭提醒和无法确认。
- `dotnet run -c Release --project tests/OutlookTasks.Tests --no-restore` 从缺少时区投影接口及测试名冲突开始，最终 67 项通过。`pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 通过 946 项（含 248 项 WPF），零警告零错误。`pwsh -NoProfile -File scripts/Test-Automation.ps1 -Configuration Release -ExerciseScope` 通过 CLI 和 MCP 的授权夹具测试。`node scripts/Build-Docs.cjs` 重建离线版。
- 未读取真实账户、任务或邮件正文，未设置提醒。下一步复验干净包。真实 Outlook 的无时区时间解释仍需专门的实机验证。

### P6.6 · 预览包快捷入口和托盘联测

- 从 `a87b956` 继续。干净分支执行 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`。494 个文件通过，ZIP SHA-256 为 `AB11094CCA63713D17DCA940B71AB0D72FF0B387AD4882B1655830B18E4E4DE9`。已核对程序与提交、运行时、WPF、CLI、MCP、审批、模拟来源、重启和隔离 Codex。仅本机预览，未创建标签或上传包。
- 新增启动验收最初找不到托盘测试程序，补齐后按上述 SHA 核对同一 ZIP 和每个解压文件，执行 `Test-PreviewLauncher` 通过，现已纳入 `-VerifyApps`。`pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 通过 946 项，零警告和错误。`node scripts/Build-Docs.cjs` 更新阅读版。下一步在新提交完整串跑。

### P6.7 · 上次读取时间和本机待核对提示

- 从 `65bd27d` 继续。该提交的 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex` 整轮通过 494 个文件、包内托盘与启动器联测，SHA-256 为 `38F2A1C485203A0B76C28C191A85C331FCC71DD2224039ED795EA9B968B37434`。
- `dotnet run --project tests/Desktop.Tests -c Release --no-restore` 先复现单条保存改变整表读取时间，再复现待处理数量缺失。改用已保存的来源读取时刻，桌面按可见范围保守汇总。界面和授权查询复用队列分类，未变更 CLI 或 MCP 契约。
- `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 通过 958 项，含 WPF 260 项，无警告与错误。`pwsh -NoProfile -File scripts/Test-Automation.ps1 -Configuration Release -ExerciseScope` 通过双端模拟来源复验。`node scripts/Build-Docs.cjs` 重建离线阅读版。未访问真实账户。

### P6.8 · Windows x64 独立预览交付复验

- 从 `6737eb4` 干净工作树执行 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`。958 项离线检查通过，包内 260 项 WPF 与 7 项本机 ZIP 复验通过，运行时、托盘、生命周期、模拟来源、CLI、MCP 和隔离 Codex 实测通过。
- `WindowsCalendar-0.1.0-preview-win-x64-standalone.zip` 共 76,574,056 字节，SHA-256 为 `2FD6B0F6A0C78A75C830A85C9911C6BFD2C7C326B5A7CFFE1A5AB60F7A1E9BA2`。在单独交付目录中重新解压，比对全部 494 个文件。再执行 `Test-PreviewLauncher` 和针对独立空演示会话的 `scripts/Test-Automation.ps1 -Configuration Release -PreviewDirectory <解压目录> -ExpectUnavailable`。现有用户进程和配置未做替换。
- 用包内组件运行 `dotnet <测试目录>/Desktop.Tests.dll --render-widgets`，离屏导出 12 张样例，与前一批同日同场景渲染逐一比对。`node scripts/Build-Docs.cjs` 重建说明。交付物在忽略目录中，本地 ZIP、预览图和真实账户数据不提交。此次只保存验收记录，无新版程序、标签或发布。

### P6.9 · 登录启动、竖排日期和应用图标

- 从 `5946f96` 继续。`dotnet run --project tests/Desktop.Tests -c Release --no-restore -- --render-widgets` 在旧排版下复现农历字形越界。按实际轮廓居中后，普通月、闰月和星期检查通过，复看首次连接样例无缺笔。
- 在编译时生成 8 种尺寸的日历图标，嵌入桌面程序供快捷方式、窗口和托盘使用。`Assert-CalendarIcons` 在旧包复现缺失，在新构建的 EXE 与 DLL 通过。账户模式可选择登录自启，演示模式不提供入口。启动文件夹与桌面快捷方式均仅存于本机。
- `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 通过 966 项，其中 WPF 268 项，零警告与错误。`node scripts/Build-Docs.cjs` 重建阅读版。
- 从 `2a31add` 执行 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`。运行时、图标、解压后的 WPF、托盘和启动器、隔离 Codex、CLI、MCP 及模拟授权全部通过。ZIP 为 76,588,043 字节，SHA-256 为 `D0E474147B49C129B7B900F59B95D0D03B49D328467A77FD72D776D5F5AF5857`。
- 解压至独立于工作区的本机目录，使用 `Get-FileHash` 比对 494 个文件。用 `WScript.Shell.CreateShortcut` 设置桌面及当前用户启动项，`SHGetFileInfo` 复验图标。旧版从设置正常退出，`Start-Process` 先后打开启动与桌面快捷方式。`pwsh -NoProfile -File scripts/Test-Automation.ps1 -Configuration Release -PreviewDirectory <程序目录> -ExpectAccountLocked` 通过。未注销或重启系统，待下次正常登录复核。未发布版本。

### P6.10 · 本机字体设置与大字日期回退

- 从 `f99a9f3` 继续。按复用清单核对上游固定提交。新增四项字体选择、动态刷新和一键恢复。复用日期卡的竖排笔画边界检查，宽字体按可用区域等比缩小。用户字体存放于程序与仓库以外，不加入 Git 或预览包。
- `dotnet run --project tests/Desktop.Tests -c Release --no-restore` 通过 283 项 WPF 检查。用空目录和 Windows 字体验证设置、重开、回退与刷新。用 `--render-widgets` 验证默认渲染，再以本机授权字体调用 `WidgetChecks.Export` 核对深浅色样例。执行 `git check-ignore`、`git ls-files`、`git log --all` 排查字体资源，`node scripts/Build-Docs.cjs` 更新离线版。
- 从 `822fc6a` 执行 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`。981 项离线检查、包内 WPF、托盘与启动器、CLI、MCP、隔离 Codex 和模拟授权复验通过。ZIP 共 494 个文件，SHA-256 为 `DF485D7E8F776D0E24C972F5A15656F7C52604B1E2D706BFB5F3D0764B81396F`。逐一检查扩展名及本地字体文件摘要，无字体资源。
- `Get-FileHash` 核对上次交付副本，正常退出旧程序后原位更新 9 个文件。使用 `Start-Process` 打开桌面快捷方式，复核字体选择、进程版本及自启。重启应用后需自行重新连接来源。未执行账户写入、系统重启或正式发布。

### P6.11 · 记住本机连接，启动时恢复已选日历和任务清单

- 从已推送的 `a61b5a3` 继续。两路连接按当前 Windows 用户分别使用 DPAPI 保护，独立于面板、数据库和备份。iCloud 发现成功后记住登录信息，读取成功后记住可见范围和默认日历。Outlook 复用正在运行的经典版，只记住清单指纹和任务副本选项。关闭来源窗口或暂停会撤销共享，重开不恢复助手授权、定时核对或写入。
- `dotnet run --project tests/Desktop.Tests -c Release --no-restore` 覆盖虚构服务和临时目录。首次明文检查使用了不适用的字节序列比较，改用 `IndexOf` 后通过。执行 `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 共 1,025 项通过，含 322 项 WPF 和 72 项 Outlook，零警告与错误。未改变 v1 契约。
- 另用 `dotnet run --project tests/OutlookTasks.Tests -c Release --no-build -- --probe` 和加 `--activate` 的目录探针检查。仅有后台进程时，按进程判断误触发初始化向导。取消本次向导并改为核对经典版窗口后复验，不再激活。未创建配置或操作任何记录。结果见[验收](acceptance.md)。`node scripts/Build-Docs.cjs` 更新阅读版。下一步从干净提交复验独立包，真实连接需在本人登录经典 Outlook、首次设置 iCloud 后核对。

### P6.11 · 独立包和本机连接窗口验收

- 从已推送的 `253c03b` 运行 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`。1,025 项离线检查通过，解压后复验 494 个文件、322 项 WPF、7 项本地更新演练、托盘和启动器、CLI、MCP、模拟账户和隔离 Codex。ZIP 共 76,603,651 字节，SHA-256 为 `D1237DB0F9D5D6732BBA0FCD050199C05C0FD4EAF1F0BAA38AA684673B43350A`。
- `Get-FileHash` 核对本机旧包。确认没有正在使用的连接和编辑窗口，从设置正常退出，原位更新 10 个文件。用 `Start-Process` 启动桌面快捷方式，复核提交版本和两路记住选项。运行 `pwsh -NoProfile -File scripts/Test-Automation.ps1 -Configuration Release -PreviewDirectory <程序目录> -ExpectAccountLocked` 通过。用 `node scripts/Build-Docs.cjs` 更新离线版。尚待本人完成首次选择和真实重启复验。未打标签或发布。

### P6.12 · 在本机长期保存自动化权限

- 从已推送的 `59d34aa` 继续。「应用选择」将完整授权单独保存在当前 Windows 用户的 DPAPI 文件中。关闭来源、暂停、隐私或退出仅停止本次共享。原来源完整读取后恢复查询、字段与修改申请权限。「撤销全部」清除保存的授权，暂停时无需展示来源即可撤销。未批准的操作不随权限恢复。
- `dotnet run --project tests/Desktop.Tests -c Release --no-restore` 从缺少权限持久化接口开始，后续复现隐藏的同名日历未阻止授权。按完整目录检查重名后通过。执行 `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release`，共 1,051 项通过，含 348 项 WPF 和 56 项契约，零警告与错误。
- `pwsh -NoProfile -File scripts/Test-Automation.ps1 -Configuration Release -ExerciseScope` 验证 CLI 和 MCP 从同一临时目录恢复授权，详见[验收](acceptance.md)。未改变 v1 工具或结果结构。`node scripts/Build-Docs.cjs` 刷新离线版。下一步从干净提交复验独立包，不代替用户授予真实来源权限。

### P6.12 · 独立包与本机权限窗口复验

- 从已推送的 `a748d50` 执行 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`。1,051 项离线检查、包内 348 项 WPF、7 项更新演练、模拟授权、CLI、MCP、隔离 Codex、启动器和托盘复验通过。独立 ZIP 为 76,607,872 字节，SHA-256 为 `1A6DE2C3E6E80C822814145E4A5A8DBA5E8D145B07AB516DAC40EE81775FB682`。
- 用 `Get-FileHash` 比对安装前后各 494 个文件，核对两个快捷方式。用 `wcal.exe system status --json` 核对权限级别，确认没有活动共享及打开的编辑窗口，从设置正常退出后原位更新 10 个文件。用 `Start-Process` 打开桌面快捷方式，核对进程版本和窗口，结果见[验收](acceptance.md)。`node scripts/Build-Docs.cjs` 更新离线版。未设置真实授权，未进行账户写入、发布或打标签。真实授权跨登录效果仍待本人验证。

### v0.1.1 · 固定首版发布源码

- 从 `4ee9299` 继续。首次核对 GitHub 未发现标签、草稿或公开版本，默认分支 main 可快进。为区别 0.1.0 本机预览，使用 0.1.1。核对运行时、存储依赖与第三方声明，增加本机正式包、源码归档、清单签名及复验。发布密钥仅存于本机 Windows 密钥存储，验签脚本内置公钥。
- `dotnet restore WindowsCalendar.slnx --locked-mode -p:NuGetAudit=false` 和 `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 通过，含 1,051 项离线检查，零警告与错误。`node scripts/Build-Docs.cjs` 同步阅读版。下一步从干净提交构建、下载草稿复验，发布后再匿名核对。勿替换用户正在运行的版本。

### v0.1.1 · 正式发布与公开下载复验

- `git merge --ff-only codex/p0-desktop` 快进 main。核对远端后用 `git tag -a v0.1.1` 固定提交，在干净的 main 运行 `pwsh -NoProfile -File scripts/New-Release.ps1 -KeyName <本机签名密钥名>`。1,051 项离线检查、包内桌面、托盘、CLI、MCP、模拟账户权限及隔离 Codex 验证通过。核对源码 187 个文件及运行包 494 个文件，仅推送这一枚标签。
- 用 GitHub Releases API 建立草稿并上传五件资产。分别下载草稿和公开版，在空目录用 `pwsh -NoProfile -File scripts/Test-Release.ps1 -Directory <下载目录> -CheckSource` 验签、重建源码归档并验证暂存。两个阶段均执行 `Test-PreviewLauncher` 和一次性隔离脚本 `Test-ManualUpgrade.ps1`，草稿另执行 `scripts/Test-Automation.ps1 -Configuration Release -PreviewDirectory <解压目录> -ExerciseLifecycle`。草稿通过后原样发布，匿名 Latest、运行包链接和应用内检查通过，详见[验收](acceptance.md)。未使用 Actions、未操作实际账户内容或替换正在使用的安装。
- 切回开发分支，运行 `node scripts/Build-Docs.cjs` 记录结果。后续关注真实授权跨登录恢复、Dot、D02 和 D03。EXE 暂无 Authenticode，仍需手动解压更新。

### P6.13 · iCloud 重复日程与跳过详情

- 从已推送的 `6c5407b` 继续。用仓库内 .NET 10.0.405 执行 `dotnet run --project tests/ICloud.Tests -c Release --no-restore`，先复现跨年间隔日程在服务端原样返回规则时整组遗漏，再复现无效改期多出一条。修复后按原发生键统一服务端与本地结果，支持例外、排除与只读保护。详见[同步约定](sync-contracts.md)。
- `dotnet run --project tests/Desktop.Tests -c Debug --no-restore` 核对五种布局、月份色点、日期详情、读取汇总与折叠的跳过详情。运行 `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release`，1,135 项检查通过，零警告与错误。执行 `pwsh -NoProfile -File scripts/Test-Automation.ps1 -Configuration Release -ExerciseScope`，两端模拟账户的查询、只读保护、重启与撤权通过。未改 v1 契约。
- 用 Node.js 24 和 marked 17.0.5 执行 `node scripts/Build-Docs.cjs`。下一步从干净提交复验本地独立预览包。真实 iCloud、手机和 Dot 未验。未替换正在运行的版本，未发版或打标签。

### P6.13 · 独立预览包与界面复验

- 从干净提交 `d8c207a` 执行 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`。1,135 项离线检查通过。解压后通过 364 项 WPF、7 项更新包检查、演示区 18 项工具、隔离 Codex、模拟账户 CLI 与 MCP、暂停与重启、启动器和托盘验证。用 `Get-FileHash` 比对打包与解压目录，另用临时测试项目 `dotnet run --project Render.csproj -c Release -p:NuGetAudit=false` 离屏查看三种界面。摘要与结果见[验收](acceptance.md)。
- 运行 `node scripts/Build-Docs.cjs` 更新离线阅读版。此包仅供本地预览，未替换用户安装、改动真实日历、打标签或更新公开发布。下一步在实际选择的 iCloud 日历中只读核对重复日期与手机显示，若仍有跳过，先查看本次读取的跳过详情。

### P6.13 · 本机更新与真实日历只读核对

- 从已推送的 `59f261f` 继续。用 `Get-FileHash` 核对两版 ZIP，按压缩包逐文件核对原安装和待安装目录。用 `wcal.exe system status --json` 核对账户模式和自动化权限。确认没有活动编辑窗口后，从 WindowsCalendar 设置正常退出。仅在本机备份将替换的 16 个程序和说明文件，用 `Copy-Item` 更新原位置，再核对全部 494 个文件。旧版完整独立包及替换前的文件仍可回退。未复制账户数据。
- 使用 `Start-Process` 传入 `--restart --settings`，通过日历窗口查看启动统计并只读刷新。核对列表、首末详情和重启后的相同时间范围，对照 iCloud 的分段只读查询。用 `Get-Process`、`wcal.exe system status --json` 及两处快捷方式的目标复核当前实例。保留桌面和托盘运行。未改变授权、写入远端、退出经典 Outlook、打标签或发布。
- 运行 `node scripts/Build-Docs.cjs` 更新离线版。后续真实例外验证需要另选获准的测试系列。尚未核对下一次 Windows 登录、手机界面或 Dot。本次没有记录日历原件及请求响应，不能仅凭结果判断服务端和本地哪条展开路径生效。

### P6.14 · 多来源日历、待办和列表

- 从已推送的 `7b75313` 继续。用仓库内 SDK 执行 `dotnet run --project tests/Desktop.Tests -c Debug --no-restore` 和 `dotnet run --project tests/ICloud.Tests -c Release --no-restore`。先在隔离副本重现列表重复，加入按来源和系列分组的测试。恢复旧设置时又发现同名替代日历被建议为默认，修正后复测通过。检查了离屏绘制的虚构列表、月历、清单和账户窗口，未保存真实内容。
- `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 通过 1,268 项，零警告和错误，包含 56 项 v1 契约检查。无工具输入输出结构变化。运行 `pwsh -NoProfile -File scripts/Test-Automation.ps1 -Configuration Release -ExerciseScope` 核对 CLI 和 MCP，跨清单筛选、订阅隔离、完整系列查询、逐项审批与撤权均通过。[验收记录](acceptance.md)列出覆盖范围。
- 使用 Node.js 24 和隔离目录内的 marked 17.0.5 执行 `node scripts/Build-Docs.cjs`。下一步本机复验 Windows x64 独立预览包。真实多账户、多清单、外部订阅和手机显示待验。本轮不使用真实来源、修改系统代理、打标签或发布。

### P6.14 · Windows x64 独立预览包

- 从已推送的 `dcb6f39` 执行 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`。1,268 项离线检查再次通过。解压后复验桌面、两端模拟账户筛选、独立 Codex 注册与审批、暂停、重启、草稿、启动器与托盘通过。另以 `Get-FileHash` 逐一比对 494 个文件，摘要见[验收记录](acceptance.md)。
- 执行 `node scripts/Build-Docs.cjs` 重建离线版。本次保留本机运行版本，未在 GitHub 发版。后续若在真机验证，先核对程序完整产品版本，选定可用的账户与订阅。未获单独授权前不写真实记录。

### P6.14 · 原位更新和重启

- 从已推送的 `34fe934` 继续。用 `Get-Process`、`wcal.exe system status --json` 核对运行实例与权限。用 `Get-FileHash` 和 ZIP 条目摘要核对旧版 `d8c207a` 和新版 `dcb6f39`。备份 8 个有变化的程序文件，从设置正常退出，确认进程已退出和文件可独占后，用 `Copy-Item` 原位替换。安装目录 494 个文件均匹配新版。
- 通过 `Start-Process` 以 `--restart --settings` 重启，复核提交、单实例、两路读取、权限、快捷方式、原配置和数据库，结果见[验收](acceptance.md)。仅更新本机程序，未修改真实记录、退出 Outlook 或发布版本。用 `node scripts/Build-Docs.cjs` 重建离线版。后续仍需在合适的测试来源验证跨账户、多个清单及公网订阅。

### P6.15 · 默认后台刷新与已授权的助手访问

- 从已推送的 `7ee23c0` 继续。用 `git status -sb`、`git remote -v`、`git log -5 --oneline`、`git ls-remote --symref origin HEAD refs/heads/codex/p0-desktop` 核对远端。开发分支领先默认分支 7 个提交。账户模式复用两路连接，窗口关闭时隐藏，暂停或退出时释放。未更改 v1 契约和已保存的权限格式。
- 执行 `dotnet run --project tests/Desktop.Tests -c Release --no-restore` 通过当时的 464 项检查。补充故障重试及失效密码用例后，`pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 通过 1,301 项，零警告和错误。`pwsh -NoProfile -File scripts/Test-Automation.ps1 -Configuration Release -ExerciseScope` 通过模拟账户 CLI 与 MCP 对照。见[验收记录](acceptance.md)。
- 使用 Node.js 24 与隔离目录中的 marked 17.0.5 运行 `node scripts/Build-Docs.cjs`。下一步从干净提交复验独立包，按原模式更新本机并观察后台读取时间。实际账户的首次助手授权仍由本人选择，不替用户开通。

### P6.15 · 独立包与本机更新

- 从已推送的 `1f1e6bd` 在干净工作区执行 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`。离线检查和解压复验通过。用 `Get-FileHash` 及 ZIP 条目摘要核对两个版本、解压副本和安装目录，备份 10 个差异文件。
- 通过本机 PowerShell 核对 `Get-Process`、`wcal.exe system status --json` 和窗口状态。从设置正常退出，检查文件可独占后用 `Copy-Item` 原位替换，再以 `Start-Process` 传入 `--restart --settings`。检查单实例、原模式、配置、快捷方式及来源状态。未退出经典 Outlook，未向真实账户写入，未打标签或发版。
- 在本机用 Windows UI Automation 查看两路刷新开关，关闭来源窗口后观察设置中的上次读取时间，确认 Outlook 连续推进两次、iCloud 推进一次。用包内 `wcal.exe mcp serve --stdio` 与 CLI 对照运行状态，仅有诊断权限。已打开「自动化权限」供本人选择，未更改授权。见[本机验收](acceptance.md)。下一步在本人选择共享范围后复验真实环境 CLI 和 MCP。手机端传播时间、长时间休眠恢复和 Dot 仍待验证。用 `node scripts/Build-Docs.cjs` 重建离线版。

### P6.16 · 重名日历分别授权

- 从已推送的 `7b78508` 继续。执行 `git status -sb`、`git remote -v`、`git log -5 --oneline`、`git ls-remote --symref origin HEAD refs/heads/codex/p0-desktop` 和 `git rev-list --left-right --count origin/main...HEAD`，确认开发分支领先默认分支 9 个提交。先更新 v1 来源和预览字段说明与样例，`pwsh -NoProfile -File contracts/v1/Test-Contracts.ps1` 通过 56 项。
- 按本机来源 ID 授权，显示名与保存的原名分开。双端测试用两个同名、相同资源路径及 UID 的虚构日历验证单独授权和按原目标写回。`pwsh -NoProfile -File scripts/Test-Automation.ps1 -Configuration Release -ExerciseScope` 通过。补充授权窗口标签变化检查后，`pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 通过 1,325 项，零警告和错误。见[验收记录](acceptance.md)。
- 用 Node.js 24、隔离目录内的 marked 17.0.5 和 `node scripts/Build-Docs.cjs` 更新离线版。下一步从干净提交复验独立包，原位更新并检查原授权状态。首次真实授权由本人在电脑上选择。

### P6.16 · 独立包与本机更新

- 在已推送的 `878682f` 上执行 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`，通过解压复验和双端隔离测试。用 `Get-FileHash` 和 ZIP 条目摘要核对两个版本、解压副本和安装目录。备份并核对 10 个差异文件。
- 通过 `Get-Process`、`wcal.exe system status --json` 和 Windows UI Automation 核对原模式、窗口及未勾选状态，确认无编辑、审批或未应用选择。从设置正常退出，检查文件可独占后用 `Copy-Item` 原位替换，再用 `Start-Process` 传入 `--restart --settings`。保持原模式和连接，两路均已读取。未退出 Outlook，未向真实账户写入，未打标签或发版。
- 重新打开「自动化权限」，确认重名 iCloud 日历显示名可区分且均可单独勾选。未替用户授权。用 `wcal.exe mcp serve --stdio` 与 CLI 对照，仍只允许状态诊断。详见[本机验收](acceptance.md)。用 `node scripts/Build-Docs.cjs` 重建离线版。下一步在本人应用授权后核对真实 CLI 和 MCP 访问范围、重启恢复和撤权。

### P6.16 · 接入本机 Codex

- 从已推送的 `89814bf` 继续。用 `Get-FileHash` 和 ZIP 逐项摘要核对独立包与安装目录。执行 `pwsh -NoProfile -File scripts/Test-Automation.ps1 -Configuration Release -PreviewDirectory <安装目录> -ExerciseScope`，隔离账户的 CLI 和 MCP 测试通过。
- 用 `codex mcp list --json` 确认没有同名服务，执行 `codex mcp add windowscalendar -- $cli mcp serve --stdio`，其中 `$cli` 为已安装的 `wcal.exe` 绝对路径。用 `codex mcp get windowscalendar --json` 核对启用状态、路径和参数。注册保留在本机，仓库不保存个人配置。
- 更新[账户模式接入示例](automation.md)，在隔离的 `CODEX_HOME` 中首次注册并重复运行，另用已有注册验证跳过添加。两次复测均确认重复运行后配置文件摘要不变。
- 经 Windows UI Automation 核对窗口及待审批状态，从设置选择「重启应用」。重启前后均用 `codex app-server --listen stdio://` 新建临时会话，核对工具发现和 `system_status`，与 `wcal.exe system status --json` 一致。详见[验收](acceptance.md)。用 Node.js 24 和隔离的 marked 17.0.5 执行 `node scripts/Build-Docs.cjs`。后续按本人请求验证指定来源查询，Dot 和撤权仍待实测。

### P6.17 · 自动批准、删除撤销与分组全选

- 从已推送的 `5544770` 继续。先更新 v1 契约、结果和样例。运行 `pwsh -NoProfile -File .\contracts\v1\Test-Contracts.ps1`，18 项工具的 72 份样例均符合预期。更新[助手手册](automation.md)与[同步约定](sync-contracts.md)。
- 账户按来源授予删除权限，普通修改和删除的自动批准默认关闭且互相独立。预览后仍须提交，权限变化使旧预览失效。账户删除在 10 秒撤销期后重新核对原目标和版本，结果不明时不自动重发。已确认删除的 CalDAV 路径被复用或以不同版本恢复时分配新本机标识。
- iCloud 日历、经典 Outlook 清单、ICS 订阅、演示审批和账户授权各组增加全选、半选数量和取消全选。只计入可选项。账户授权需应用后生效。默认目标确认、登录启动、隐私与暂停等独立设置仍单独控制。
- 运行 `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release`，共 1,475 项通过，零警告、零错误。分别运行 `pwsh -NoProfile -File scripts/Test-Automation.ps1 -Configuration Release -ExerciseScope` 与 `-ExerciseDemoApprovals`，模拟账户双端回执、演示审批、全选与撤销通过。使用隔离的 marked 17.0.5 和 Node.js 24 运行 `node scripts/Build-Docs.cjs`。下一步从干净提交构建独立包并核对原授权。真实账户未做写入或删除。

### P6.17 · 独立包与本机验收

- 从干净提交 `3cc8c6c` 执行 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`。包内程序的界面、更新、CLI、MCP、Codex、重启恢复与启动器检查均通过。用虚构数据渲染权限界面，核对分组全选、半选横线与数量。
- 用 `Get-FileHash` 对照两版 ZIP 与安装目录，备份 10 个变更文件。通过 Windows UI Automation 核对编辑和审批窗口，从设置正常退出，按原路径原位更新并以 `--restart --settings` 重启。未中断 Outlook 或已有的 Codex stdio 连接。重启后复核 494 个程序文件和回退副本，见[验收记录](acceptance.md)。
- 分别用 `wcal.exe system status --json` 和 `codex app-server --listen stdio://` 的新临时会话核对工具发现与状态。授权保持原样，两个自动批准开关均关闭。未调用真实日程或待办的查询、写入与删除工具。后续仅在明确的测试范围内验证真实读写，Dot 仍待验。用 Node.js 24 和隔离的 marked 17.0.5 执行 `node scripts/Build-Docs.cjs` 补记结果。

### P6.18 · 指定任一获授权的日历或清单新增

- 从已推送的 `473e02c` 继续。先更新 v1 工具说明、结果结构说明和样例。运行 `pwsh -NoProfile -File .\contracts\v1\Test-Contracts.ps1`，通过 74 项。过去工具发现、来源能力、预览、桌面编辑和 CalDAV 提交均限制了新建目标。现在按来源 ID 解析，只有省略目标时才要求已授权的默认来源。
- 已有修改授权可直接用于在该来源新增，沿用原审批设置。没有修改授权的来源仍不可新增，删除权限独立。桌面新建窗口提供已核对的可写选项，无默认时等待明确选择。草稿和预览保留实际目标，核对和写入使用原账户及该日历或清单的标识。
- 执行 `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release` 和 `pwsh -NoProfile -File scripts/Test-Automation.ps1 -Configuration Release -ExerciseScope`。1,491 项检查通过，零警告和错误。模拟账户双端测试覆盖指定非默认来源、无默认授权、只读拒绝和重复申请。用 Node.js 24 和隔离的 marked 17.0.5 执行 `node scripts/Build-Docs.cjs`。下一步从干净提交构建独立包并核对本机来源能力，不创建真实记录。

### P6.18 · 实机升级与来源核对

- 在 `5651509` 执行 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`。解压复测通过。用 `Get-FileHash` 校验新旧预览包，备份有变化的程序文件，确认无未保存的修改或审批后正常退出。原位更新后用 `--restart --settings` 启动，核对单实例、窗口、账户状态、授权与回退文件。
- 升级前后分别用 `wcal.exe system status --json`、`wcal.exe source list --json` 及 `codex app-server --listen stdio://` 的临时会话核对。两端对全部已授权修改的来源均返回 `create`。原来源、默认目标及其余权限不变。未查询或写入真实日程与待办。详见[验收记录](acceptance.md)。

### P6.18 · 精简来源标记

- 从 `5651509` 继续。所有允许修改的日历和清单均可新增，在分组说明中写明规则。去掉每行重复的「可新增」，只给默认日历和默认清单附加蓝色「默认」标记。权限、接口和写入逻辑不变。
- 运行 `dotnet build tests/Desktop.Tests -c Release --no-restore` 和 `dotnet tests/Desktop.Tests/bin/Release/net10.0-windows/Desktop.Tests.dll`。首次检查发现内联标记没有包含在纯文本属性中。核对虚构数据的渲染结果，补充无障碍名称并分别验证可见文字和读屏名称后，563 项 WPF 检查通过。用 `node scripts/Build-Docs.cjs` 更新离线版。下一步从干净提交打包，复核真实窗口与授权状态。

### P6.18 · 默认标记实机验收

- 从 `1a9c3b8` 执行 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`。通过 1,492 项检查和独立包复测。用 `Get-FileHash` 核对两版 ZIP 及变更文件，确认界面选择和保存的授权一致、没有未完成的编辑与审批后，从设置正常退出。备份的 8 个程序文件及升级后的 494 个文件均已复核。
- 原路径用 `--restart --settings` 启动，恢复账户模式、面板、设置与权限窗口。用 Windows UI Automation 逐行对照查询与修改列表，只有默认目标额外显示「默认」。用 `wcal.exe source list --json` 和新 Codex 会话的 `source_list` 核对来源能力，原有授权和默认目标均未变。详见[验收记录](acceptance.md)。用 `node scripts/Build-Docs.cjs` 生成离线版。真实新增和手机同步仍待指定测试范围后验收。

### v0.1.2 · 累计更新发布准备

- 从已推送的 `a417d35` 继续。执行 `git status -sb`、`git remote -v`、`git log -5 --oneline`、`git ls-remote --symref origin HEAD refs/heads/main refs/heads/codex/p0-desktop 'refs/tags/*'` 和 `git rev-list --left-right --count origin/main...HEAD`。开发分支领先 17 个提交。GitHub Releases API 仅返回 v0.1.1。核对提交邮箱、补丁、第三方声明和本机签名公钥。
- 版本升到 0.1.2，同步首页、接入手册和包内说明。对照 [NuGet 公告](https://api.nuget.org/v3/vulnerabilities/index.json) 核对六个固定包，未命中相应版本范围。用 `pwsh -NoProfile -File scripts/Prepare-Packages.ps1 -Runtime` 核对运行时包，执行 `dotnet restore WindowsCalendar.slnx --locked-mode -p:NuGetAudit=false` 和 `pwsh -NoProfile -File scripts/Build-WindowsCalendar.ps1 -Configuration Release`。1,492 项通过，零警告和错误。
- 用 `scripts/Test-Release.ps1` 复核已下载的 v0.1.1 签名、标签提交和摘要，再按清单核对 494 个已解压的文件，供隔离升级测试使用。使用 Node.js 24 和隔离的 marked 17.0.5 执行 `node scripts/Build-Docs.cjs`。下一步在干净的 main 构建正式包，复验草稿、演示升级和匿名下载。

### v0.1.2 · GitHub 正式发布与本机升级

- 推送 `codex/p0-desktop` 并核对后，用 `git switch main` 和 `git merge --ff-only codex/p0-desktop` 快进并推送 main。核对远端与提交 `3f20d07`，执行 `git tag -a v0.1.2 -m "WindowsCalendar v0.1.2"` 和 `pwsh -NoProfile -File scripts/New-Release.ps1 -KeyName <本机签名密钥名>`。Windows 本机构建、独立包与隔离 Codex 测试通过。核对 205 个源码文件、494 个运行文件和签名，执行 `git push origin refs/tags/v0.1.2`。未使用 Actions。
- 用 GitHub Releases API 建立草稿并上传五件资产。草稿和匿名公开下载均执行 `pwsh -NoProfile -File scripts/Test-Release.ps1 -Directory <下载目录> -CheckSource`、`Test-PreviewLauncher` 和本机隔离升级脚本。草稿另执行 `pwsh -NoProfile -File scripts/Test-Automation.ps1 -Configuration Release -PreviewDirectory <解压目录> -ExerciseLifecycle`。首次演练未取得旧版演示写权限，在临时脚本中核对开关并限时等待授权状态，两次重试通过后才公开同一批资产。匿名 Latest 和升级复验见[验收记录](acceptance.md)。
- 本机用 `Get-FileHash`、ZIP 条目和 `wcal.exe system status --json` 核对预览版与公开下载。通过 Windows UI Automation 检查更新、编辑与待审批状态，备份 12 个差异文件并从设置正常退出。原位替换后以 `--restart --settings` 启动，复核设置、连接、自动化权限、快捷方式和 MCP 的 `system_status`，恢复原面板。未修改真实日程或任务，未退出 Outlook。
- `git switch codex/p0-desktop` 后运行 `node scripts/Build-Docs.cjs` 补记发布结果。此次仅补记文档，保留发布标签和 main。下一步在正常登录时确认自启，另待验证多屏、Dot 及获准范围内的真实同步。仍需手动安装，EXE 无 Authenticode 签名。

### P6.19 · Apple 节假日日历与发布流程精简

- 从工作分支 `0a31e07` 继续，`git ls-remote --symref origin HEAD` 返回 main 的 `3f20d07`。用 `Invoke-WebRequest` 对照 Apple 公共日历字段，执行 `dotnet build tests/Desktop.Tests --no-restore`，用编译后的 `IcsSubscription.ReadAsync` 按地区读取。结果见[验收记录](acceptance.md)。未使用个人凭据，未更改用户订阅。
- 运行 `dotnet run --project tests/Desktop.Tests --no-restore -- --render-holidays`，用虚构日历查看设置、浅色和深色月历。首次导出的图片被夹具文件通配符匹配，已将配置文件匹配范围缩至加密文件，隔离显示测试通过。公开源里一组完全相同的重复项已去重。
- 已将单轮验收写入 `AGENTS.md` 和发布脚本。用 `dotnet build tests/Updater.Tests --no-restore` 和 `Updater.Tests.dll --release-proof` 在隔离目录确认现有 v0.1.2 签名包可以复用验签后的展开目录。未调用签名、打标签或公开发布。
- 在干净提交 `37a38c2` 执行一次 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`。构建和单轮验收通过，桌面测试只在展开的程序上执行一次。运行 `git push origin HEAD:refs/heads/codex/p0-desktop` 并以 `git ls-remote` 核对远端提交。Git 凭据助手有路径提示，推送和远端核对均成功。
- 用 `Get-FileHash`、ZIP 条目和 `wcal.exe system status --json` 核对原程序、预览包与连接。通过 Windows UI Automation 确认无编辑或待批准请求，备份 9 个变更文件，从设置正常退出，原位更新后以 `--restart --settings` 恢复。单实例、设置入口、原有授权和两路连接均正常，详见[验收](acceptance.md)。未添加真实订阅或改写账户。用 Node.js 24 和隔离的 marked 17.0.5 执行 `node scripts/Build-Docs.cjs` 生成离线版。后续在用户选择的地区观察跨小时刷新，下次明确发版时再验证草稿单轮验收流程。

### 独立实验 · PyiCloud 读取提醒事项

- 工作分支 `codex/p0-desktop`。用 `git status -sb`、`git remote -v`、`git log -5 --oneline`、`git ls-remote --symref origin HEAD` 和 `git rev-list --left-right --count origin/main...HEAD` 确认远端和分支。并行进行的 P6.20 已单独推送到 `1347457`，没有混入本次工具提交。
- 在隔离目录执行 `python -I -m venv .tools/reminders-py`，核对 PyPI wheel 的 SHA-256 与上游标签。用 `pwsh -NoProfile -File probes/icloud-reminders/Install.ps1` 检查已装依赖、执行离线测试。补齐旧版路径后执行 `.tools\reminders-py\Scripts\python.exe -I -B probes\icloud-reminders\test_probe.py`，9 项通过。依赖、固定提交和许可见工具目录说明。
- 本人通过本机验证窗口依次登录，程序按地区加密会话。旧版读取按服务能力触发，不按地区推断。修正无控制台启动问题，关闭验证窗口后运行 `.\probes\icloud-reminders\Start.cmd --recheck-saved` 复核两区，详见[验收证据](acceptance.md)。用 Node.js 24、隔离的 marked 17.0.5 和 `node scripts/Build-Docs.cjs` 更新离线版。
- 主程序无改动。用 `Get-FileHash`、`wcal.exe system status --json` 和本机 UI Automation 核对 P6.20 并正常重启。未重打包或发版。当前停留在独立只读验证，未验证长期有效性、完整字段、共享清单或写入。若后续需要扩展，先单独确定范围，保留现有 Outlook 路径。

### P6.20 · 待办字段、条目右键与同账户移动

- 从已推送的 `58aa1da` 继续，`git status -sb`、`git remote -v`、`git log -5 --oneline`、`git ls-remote --symref origin HEAD` 核对默认分支和工作分支。用 MCP 的 task_list、task_get 以及经典 Outlook 的 Items.Restrict 和 PropertyAccessor 仅读取指定测试项，见[验收记录](acceptance.md)。不复用先前真实试写授权。
- 先更新契约，`pwsh -NoProfile -File contracts/v1/Test-Contracts.ps1` 通过 75 项。修正缺少引用和测试可空检查后，`dotnet build WindowsCalendar.slnx --no-restore` 和 `dotnet build tests/Desktop.Tests --no-restore` 零警告、零错误。用 PowerShell 和 WPF RenderTargetBitmap 检视虚构清单、按钮两种状态和编辑器。Node.js 24、隔离的 marked 17.0.5 和 `node scripts/Build-Docs.cjs` 更新离线版。
- 在干净提交 `4a8f406` 运行一次 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`，单轮预览验收通过。已用 `git push origin HEAD:refs/heads/codex/p0-desktop` 备份，`git ls-remote` 与 `git rev-parse HEAD` 一致。Git 凭据助手有本机路径提示，未影响远端更新。未打标签。
- 用 `Get-FileHash`、ZIP 条目、`wcal.exe system status --json` 和 Windows UI Automation 验证旧程序及新包、无编辑与待批准请求。备份后从设置正常退出并原位更新，按原模式重启。通过 MCP 的 `task_list`、CLI 的 `task list --input - --json` 和桌面切换「我的一天」核对测试组，已恢复原筛选。详见[验收](acceptance.md)。用 `node scripts/Build-Docs.cjs` 同步离线版。
- 实际账户只验读取。后续可在另获授权的临时记录上核对任务字段回传及同账户移动。分步数据来源仍待确认，暂不为卡片或空白处设计新的右键操作。

### P6.21 · 桌面快捷操作、手动排序、时间点与 ICS 系统代理

- 基于已推送的 `24302c0`。用 `git status -sb`、`git remote -v`、`git log -5 --oneline` 和 `git ls-remote --symref origin HEAD refs/heads/codex/p0-desktop` 核对工作分支和默认分支。独立提醒事项探针保持不变。
- 先修改 v1 输入、输出和样例，运行 `pwsh -NoProfile -File contracts/v1/Test-Contracts.ps1`，76 项通过。修正排序标识变量重名后，`dotnet build WindowsCalendar.slnx --no-restore` 零警告、零错误。用 PowerShell 和 WPF RenderTargetBitmap 在隔离目录检视虚构待办、手柄、归属日和仅开始时间表单。用 Node.js 24、隔离的 marked 17.0.5 执行 `node scripts/Build-Docs.cjs`。
- 用经典 Outlook 的 Items.Restrict 和 PropertyAccessor 只读复核之前指定的测试项，确认创建时间和归属日存储形式。未写入真实账户或更改系统网络策略。
- 基于干净的 `70ae95b` 运行一次 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`，1,582 项检查和 CLI、MCP、Codex 联测通过。运行 `git push origin HEAD:refs/heads/codex/p0-desktop` 并以 `git ls-remote` 复核远端提交。凭据助手有路径提示，已确认远端更新。未打标签或发布。
- 用 `Get-FileHash`、ZIP 条目、`wcal.exe system status --json` 和 Windows UI Automation 核对包、编辑窗口、审批与来源。备份 9 个文件后正常退出，替换程序并以 `--restart --settings` 重启，核对原模式、原窗口和两路连接。用 `task list --input - --json`、MCP 的 `task_list` 和桌面筛选复核指定测试组，见[验收](acceptance.md)。再用 `node scripts/Build-Docs.cjs` 同步离线版。
- 后续在另行明确授权的测试范围内核对真实写回和手机同步。实际代理连通性待验，若环境要求代理认证或拒绝 IP 隧道，仍保持公网地址校验。

### P6.22 · 修复按域名分流的系统代理读取 ICS 超时

- 从已推送的 `d0d8b6f` 继续。执行 `git status -sb`、`git remote -v`、`git log -5 --oneline`、`git ls-remote --symref origin HEAD refs/heads/codex/p0-desktop` 和 `git rev-list --left-right --count origin/main...HEAD`，工作分支领先默认分支 8 个提交。
- 用隔离目录的 .NET 10 探针执行 `dotnet run --project Check.csproj`，对照上一版本的代理隧道与按域名连接的结果。只记录网络阶段和条目数量，见[验收](acceptance.md)。不修改系统网络设置。
- 新增代理域名选项、逐本保存与超时提示，补充模拟 CONNECT、旧配置和界面用例。保持直连、旧 IP 隧道、同源跳转及 TLS 校验。订阅仍仅供桌面读取。用 Node.js 24 和隔离目录内的 marked 17.0.5 运行 `node scripts/Build-Docs.cjs`。
- 从干净提交 `745a46e` 运行一次 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`，1,615 项检查及应用联测通过。用隔离探针 `dotnet run --project FeedWindow.csproj` 驱动包内 WPF 控件，添加指定链接、从加密设置重新加载并清除测试订阅。运行 `git push origin HEAD:refs/heads/codex/p0-desktop`，凭据助手有路径提示，已用 `git ls-remote` 核对远端提交。
- 用 `Get-FileHash` 和 ZIP 条目核对新旧包、安装目录和备份。上轮安装脚本预计说明文件也有变化，第一次预检在退出前停止。核实本轮说明文件相同后，仅备份并替换 8 个程序文件。用 `wcal.exe system status --json` 和 Windows UI Automation 核对原模式、编辑、审批和授权，从设置正常退出，以 `--restart --settings` 恢复后检查单实例与连接。补记结果并重新生成离线文档。没有打标签或正式发布。后续可验证长期每小时刷新及其他代理环境。

下一轮离开工作区前执行 `git status -sb`、`git rev-parse HEAD`，再运行 `git ls-remote origin "refs/heads/$(git branch --show-current)"`。本地与远端 SHA 应一致。若未推送，交接时明确标注目前只有本机副本。
