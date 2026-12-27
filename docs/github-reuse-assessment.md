# 开源项目评估与复用范围

_源码审查基线 · 适用于[方案 2.0](development-plan.md) · 具体引入文件须在开发时再核对_

---

**选择 WinMacCalendar 作为桌面与日历的改造基础，待办分别接入经典 Outlook 和可选的 PyiCloud 提醒事项。** 下面的上游链接固定在审阅过的提交，避免分支变化使结论失去依据。

## P6.23 · 提醒事项

可选组件通过 [PyiCloud 2026.12.4](https://github.com/timlaing/pyicloud/tree/932e90af7185d5d297e204ccb3ebb2dc8eec8654) 在本机认证、读取、校验版本并提交普通提醒事项。对照了该版本的会话、CloudKit 模型、分页、文本合并、附件与闹钟代码。仅在确认没有新版个人数据区时按 [1.0.0 的只读请求](https://github.com/timlaing/pyicloud/blob/332cc9fa767862480c27253233c2cfdf9f2ea0d9/pyicloud/services/reminders.py) 取旧版清单。旧版写入由项目现有 CalDAV 客户端按 [RFC 4791](https://www.rfc-editor.org/rfc/rfc4791) 处理 VTODO，未引入旧版写入实现。原文件清单和 MIT 许可见 [PyiCloud 说明](https://github.com/EvanStrange27/WindowsCalendar/tree/codex/p0-desktop/third-party/PyiCloud)。不引入家庭共享、自动重试写入、其他服务、工作流或上游配置。独立验证工具继续排除在发布包以外。

## 🔍 GitHub 上已有的实现

按 Windows 桌面常驻、iCloud 双向日历、Microsoft To Do 和 CalDAV 等条件搜索。下表列出最值得对照的四个项目。日期为所查默认分支提交的 UTC 日期，链接可定位当时版本。审查了源文件和部分测试，尚未编译、运行或接入真实账户。

| 项目与版本 | 提交日期 · 许可证 | 已有实现 | 对本项目的用途 |
|---|---|---|---|
| [WinMacCalendar](https://github.com/Yummy-He/WinMacCalendar) · [bc25401](https://github.com/Yummy-He/WinMacCalendar/commit/bc25401fa23aa8a744419f796ea5c7514e76cdfd) | 2026-12-14 · MPL-2.0 | 中文 WPF 桌面组件、多本 iCloud 日历、普通日程增删改、离线保存 | **主项目**。保留桌面和日历模块，新增 Outlook 待办，修正默认日历和冲突处理。[^1][^2] |
| [Windows-Calendar](https://github.com/bforbenny/Windows-Calendar) · [f62abee](https://github.com/bforbenny/Windows-Calendar/commit/f62abee56d2d8033463328e2b92e3f7574e19bd5) | 2026-11-12 · MIT | 微软待办多清单、增量拉取、待上传队列、按字段提交、冲突处理及测试 | **待办参考**。原登录依赖组织目录 ID，同时申请微软日历权限。只参考冲突测试与字段保护，实际接入使用经典 Outlook。[^3][^4] |
| [Task-Flyout](https://github.com/SherlockChiang/Task-Flyout) · [0a7af27](https://github.com/SherlockChiang/Task-Flyout/commit/0a7af27b91dbd2ad8d72f07e8063fe14b8d027ab) | 2026-11-11 · GPL-3.0 | 同一个弹窗里处理 iCloud 日程与微软待办，已有两路读写 | **功能对照**。交互以任务栏弹窗为主。新建取首个可写日历或第一张待办清单，微软登录还请求邮件读写和发送权限。[^5][^6] |
| [DesktopWidgets](https://github.com/Karlos5000/DesktopWidgets) · [5bed717](https://github.com/Karlos5000/DesktopWidgets/commit/5bed7172120e90c5a9d23b86b5e57b89b0081ca5) | 2026-12-13 · MIT | WPF 桌面层、个人微软账户、待办列表、添加、完成状态与删除 | **桌面对照**。可以参考勾选交互与窗口层级。未见 iCloud 日历接入或完整的待办字段编辑。[^7] |

### WinMacCalendar 覆盖了多少

从首版抽出以下八项分别检查。**前四项有对应实现**，其余四项需要补齐。每项工作量差异很大，不能据此推算工期减半。提醒编辑、敏感数据保护和安装升级另行验收。

| 核心能力 | 源码结论 | 我们需要做的事 |
|---|---|---|
| 1. 桌面常驻，响应 Win+D | 已实现窗口层级切换 [^1] | 在本机检查显示桌面后能否点选待办，打开别的应用后是否仍在下层 |
| 2. 多本 iCloud 日历 | 已实现发现、权限与显示筛选 [^1] | 验证账户地区、同名日历和只读日历，区分显示开关与写入目标 |
| 3. 普通日程双向增删改 | 已实现标题、起止、全天、地点、备注及云端读写 [^2] | 补单个提前提醒。重复系列和邀请先保留只读保护 |
| 4. 日程离线编辑 | 已实现本地待上传标记与重试 [^2] | 做断网、重启、恢复网络和创建超时测试 |
| 5. 默认写入 iCloud「工作」 | 当前选中可见可写列表第一项，本机日历也可能排首位 [^8] | 保存账户和日历标识。目标不可用时提示重选，不自动转存其他日历 |
| 6. 个人 Outlook 待办双向读写 | 需新增 | 接入经典 Outlook 任务对象，选定与手机匹配的清单，支持新增、编辑、勾选、恢复和删除 |
| 7. 待办离线编辑与防重复 | 需新增 | 操作入队。保存中断时先查询原对象，无法判断时保留待核对状态，避免重复创建 |
| 8. 两端并发修改时保留两个版本 | 日程已有版本检查，但测试预期为远端优先 [^9] | 保存原版、本机修改和云端当前版，发生冲突时显示差异，再选择保留哪一版 |

### 实际复核记录

P0.1 在 Git 忽略的隔离检出区用 `git checkout --detach bc25401fa23aa8a744419f796ea5c7514e76cdfd` 和 `git rev-parse HEAD` 核对固定版本，检查 LICENSE、README、项目文件、桌面层、窗口与 CalDAV 代码。上游为 .NET 9 WPF + WinForms，引用 Microsoft.Data.Sqlite 9.0.11 与 Ical.Net 5.2.4。基础面板由本项目实现，使用 Windows 系统字体，未引入上述依赖、资源和工作流。

P0.2 经用户确认改用 WinMacCalendar 美术风格。按同一提交选择性引入以下 MPL-2.0 源码。许可与来源说明随本机构建复制到 `third-party/WinMacCalendar/`。

| 原文件 | 本地修改 |
|---|---|
| `Services/Desktop.cs` | `src/Desktop/DesktopLayer.cs` 保留图标宿主发现、工具窗和层级保护。去掉自启、内存整理、辅助窗口及全局事件钩子。按图标窗口邻接位置复核层级，持续失败进入兼容模式 |
| `Widget/CalendarCard.cs` | `src/Desktop/Widgets/CalendarCard.cs` 沿用超椭圆、主题、月历和日期布局。待办共用轮廓，替换字体加载和大字数字绘制 |
| `Widget/AgendaViews.cs`、`Widget/TimelineViews.cs`、`Services/Dates.cs` | 放在 `src/Desktop/Widgets/`，调整命名空间，使用本机只读视图模型 |

P0.4 对照了固定提交的 `CalDAV/ICloud.cs`，重新实现受限读客户端。没有导入上游账户存储、日历正文覆盖逻辑或字体。

P6.10 对照固定提交 `bc25401fa23aa8a744419f796ea5c7514e76cdfd` 的 `Widget/WidgetFonts.cs` 与 `Widget/CalendarCard.cs`，核对中文、拉丁正文、大号文字和日期数字分工。保留已有日历文件的 MPL-2.0 声明，独立实现本机字体选择和缺字回退。上游字体不属于源码许可范围。仓库、构建及预览包均不引入字体资源，运行时由用户自行提供。

## 🗃️ 第一轮导入顺序

1. 将 `Yummy-He/WinMacCalendar` 的 `bc25401fa23aa8a744419f796ea5c7514e76cdfd` 检出到独立工作目录。记录来源链接、提交、原许可和修改清单。不要导入其 Git 历史、现成程序、个人配置、工作流或字体压缩包。
2. 先验证 `Services/Desktop.cs` 与演示面板，隔离 Win32 桌面层。比对 `MainWindow.cs` 和 `Widget/Dialogs.cs`，将账户选择、可见范围与默认目标分离。不要把所有写入都放在窗口类。
3. 评估 `CalDAV/ICloud.cs`、`Services/Events.cs` 和 `Storage/CalendarStore.cs`。复现断网与版本冲突测试，先增加保留两端副本、目标日历丢失、提醒无损往返与缓存保护测试。将上游 .NET 9 迁移到 .NET 10 后再测。[^9][^10]
4. 微软待办走经典 Outlook 的任务对象。原先研究的 Graph 登录、增量令牌和权限申请不在当前实施路径中。独立接口保留以后更换实现的能力。微软的应用、同步服务与经典任务安排不同，发版前复核官方说明并做真机回归。[^11]
5. 单独实现托盘、更新器、CLI 和 MCP。不得直接引入其他仓库的发布密钥、账号信息、项目标识或未审查代码。审查结果和实际引入的文件分开记录。

**许可与资源。** 若分发含 MPL-2.0 代码的版本，应按许可提供受覆盖的源码及修改，保留原声明和获取方式。复用 MIT 源码时附版权与许可。上游注明 SF Pro 和苹方不在源码许可范围内，首选 Windows 已安装的系统字体，不随包分发。Task Flyout 仅作功能对照。实际引入范围见上表。[^12]

## 📚 固定版本的代码和说明

[^1]: WinMacCalendar。[桌面层切换](https://github.com/Yummy-He/WinMacCalendar/blob/bc25401fa23aa8a744419f796ea5c7514e76cdfd/Services/Desktop.cs#L361-L405)、[获取日历和权限](https://github.com/Yummy-He/WinMacCalendar/blob/bc25401fa23aa8a744419f796ea5c7514e76cdfd/CalDAV/ICloud.cs#L107-L128)、[多日历显示设置](https://github.com/Yummy-He/WinMacCalendar/blob/bc25401fa23aa8a744419f796ea5c7514e76cdfd/MainWindow.cs#L1169-L1176)。
[^2]: WinMacCalendar。[普通日程字段](https://github.com/Yummy-He/WinMacCalendar/blob/bc25401fa23aa8a744419f796ea5c7514e76cdfd/Services/Events.cs#L222-L236)、[编辑限制](https://github.com/Yummy-He/WinMacCalendar/blob/bc25401fa23aa8a744419f796ea5c7514e76cdfd/Services/Events.cs#L191-L192)、[保存待上传记录](https://github.com/Yummy-He/WinMacCalendar/blob/bc25401fa23aa8a744419f796ea5c7514e76cdfd/MainWindow.cs#L1395-L1427)、[云端上传与增量同步](https://github.com/Yummy-He/WinMacCalendar/blob/bc25401fa23aa8a744419f796ea5c7514e76cdfd/CalDAV/ICloud.cs#L137-L251)。
[^3]: Windows-Calendar。[清单发现与增量同步](https://github.com/bforbenny/Windows-Calendar/blob/f62abee56d2d8033463328e2b92e3f7574e19bd5/WindowsCalendar.Core/Graph/GraphSync.Tasks.cs#L26-L145)、[待办字段](https://github.com/bforbenny/Windows-Calendar/blob/f62abee56d2d8033463328e2b92e3f7574e19bd5/WindowsCalendar.Core/Graph/GraphTasks.cs#L13-L140)、[上传队列](https://github.com/bforbenny/Windows-Calendar/blob/f62abee56d2d8033463328e2b92e3f7574e19bd5/WindowsCalendar.Core/Graph/GraphSync.cs#L416-L508)。
[^4]: Windows-Calendar。[登录和权限](https://github.com/bforbenny/Windows-Calendar/blob/f62abee56d2d8033463328e2b92e3f7574e19bd5/WindowsCalendar/Ms365Auth.cs#L20-L47)、[任务同步测试](https://github.com/bforbenny/Windows-Calendar/blob/f62abee56d2d8033463328e2b92e3f7574e19bd5/WindowsCalendar.Core.Tests/GraphTaskSyncTests.cs#L278-L412)、[冲突比较](https://github.com/bforbenny/Windows-Calendar/blob/f62abee56d2d8033463328e2b92e3f7574e19bd5/WindowsCalendar.Core/Sync/ConflictResolver.cs#L10-L60)。
[^5]: Task Flyout。[界面说明](https://github.com/SherlockChiang/Task-Flyout/blob/0a7af27b91dbd2ad8d72f07e8063fe14b8d027ab/README.md#L24-L36)、[iCloud 写入和目标选择](https://github.com/SherlockChiang/Task-Flyout/blob/0a7af27b91dbd2ad8d72f07e8063fe14b8d027ab/Services/ICloudSyncProvider.cs#L172-L280)、[待办创建、修改、完成与删除](https://github.com/SherlockChiang/Task-Flyout/blob/0a7af27b91dbd2ad8d72f07e8063fe14b8d027ab/Services/MicrosoftSyncProvider.cs#L565-L655)。
[^6]: Task Flyout。[默认清单](https://github.com/SherlockChiang/Task-Flyout/blob/0a7af27b91dbd2ad8d72f07e8063fe14b8d027ab/Services/MicrosoftSyncProvider.cs#L241-L250)、[微软权限集合](https://github.com/SherlockChiang/Task-Flyout/blob/0a7af27b91dbd2ad8d72f07e8063fe14b8d027ab/Services/ProviderAuthorizationScopePolicy.cs#L27-L34)、[登录时申请的权限](https://github.com/SherlockChiang/Task-Flyout/blob/0a7af27b91dbd2ad8d72f07e8063fe14b8d027ab/Services/MicrosoftSyncProvider.cs#L94-L100)。
[^7]: DesktopWidgets。[支持的账户](https://github.com/Karlos5000/DesktopWidgets/blob/5bed7172120e90c5a9d23b86b5e57b89b0081ca5/README.md#L24-L44)、[桌面窗口](https://github.com/Karlos5000/DesktopWidgets/blob/5bed7172120e90c5a9d23b86b5e57b89b0081ca5/DesktopWidgets/WidgetWindow.cs#L103-L110)、[待办操作](https://github.com/Karlos5000/DesktopWidgets/blob/5bed7172120e90c5a9d23b86b5e57b89b0081ca5/DesktopWidgets/Todo/CloudTasks.cs#L23-L99)。
[^8]: WinMacCalendar。[日历顺序](https://github.com/Yummy-He/WinMacCalendar/blob/bc25401fa23aa8a744419f796ea5c7514e76cdfd/MainWindow.cs#L73-L77)、[本机日历可写](https://github.com/Yummy-He/WinMacCalendar/blob/bc25401fa23aa8a744419f796ea5c7514e76cdfd/Services/CalendarSource.cs#L15)、[新建时的预选项](https://github.com/Yummy-He/WinMacCalendar/blob/bc25401fa23aa8a744419f796ea5c7514e76cdfd/Widget/Dialogs.cs#L438-L440)。
[^9]: WinMacCalendar。[版本冲突与重试测试](https://github.com/Yummy-He/WinMacCalendar/blob/bc25401fa23aa8a744419f796ea5c7514e76cdfd/tests/Program.cs#L580-L595)、[日程正文与待上传状态](https://github.com/Yummy-He/WinMacCalendar/blob/bc25401fa23aa8a744419f796ea5c7514e76cdfd/Storage/CalendarStore.cs#L207-L213)。
[^10]: WinMacCalendar。[构建目标与字体打包](https://github.com/Yummy-He/WinMacCalendar/blob/bc25401fa23aa8a744419f796ea5c7514e76cdfd/WinMacCalendar.csproj#L4-L27)、[字体许可说明](https://github.com/Yummy-He/WinMacCalendar/blob/bc25401fa23aa8a744419f796ea5c7514e76cdfd/README.md#L234-L237)。
[^11]: Microsoft。[To Do 停用及 API 时间说明](https://support.microsoft.com/zh-cn/planner/to-do-to-planner)、[经典 Outlook 的 TaskItem](https://learn.microsoft.com/en-us/office/vba/api/outlook.taskitem)、[Outlook 与待办同步](https://support.microsoft.com/zh-cn/todo/syncing-your-microsoft-to-do-account)。
[^12]: 许可。[Mozilla MPL 2.0 常见问题](https://www.mozilla.org/en-US/MPL/2.0/FAQ/)、[WinMacCalendar 许可](https://github.com/Yummy-He/WinMacCalendar/blob/bc25401fa23aa8a744419f796ea5c7514e76cdfd/LICENSE)、[Windows-Calendar 许可](https://github.com/bforbenny/Windows-Calendar/blob/f62abee56d2d8033463328e2b92e3f7574e19bd5/LICENSE)、[Task Flyout 许可](https://github.com/SherlockChiang/Task-Flyout/blob/0a7af27b91dbd2ad8d72f07e8063fe14b8d027ab/LICENSE)、[DesktopWidgets 许可](https://github.com/Karlos5000/DesktopWidgets/blob/5bed7172120e90c5a9d23b86b5e57b89b0081ca5/LICENSE)。
