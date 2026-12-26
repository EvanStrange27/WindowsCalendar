# WindowsCalendar

_Windows 11 桌面日程与待办小组件 · P4 本地预览 · [从这里接手开发](docs/HANDOFF.md)_

---

希望按下 **Win+D** 就能看清下一场会议，在桌面勾掉一件待办，再回到 iPhone 查看同一条记录。日程保留在原来的 iCloud 日历，待办保留在个人 Outlook 清单。两个来源只在本机界面汇合。

**已可在 Windows x64 运行演示面板。** 需要 .NET 10 SDK（10.0.405 或更高的同功能带补丁）和 PowerShell 7.5+。在仓库根目录执行下列命令。第一次启动带 `--demo`，只显示虚构内容。省略参数进入空账户模式。当前没有稳定版安装包。

```powershell
pwsh -NoProfile -File .\scripts\Prepare-Packages.ps1 -Download
pwsh -NoProfile -File .\scripts\Build-WindowsCalendar.ps1
.\src\Desktop\bin\Debug\net10.0-windows\WindowsCalendar.exe --demo
```

首次联网准备依赖后即可跳过第一条命令。构建和默认测试仅使用隔离的本地包源及虚构数据。[存储依赖与许可](third-party/Storage/NOTICE.md)。

按 **Win+D** 查看组件，点待办圆圈勾选，在「已完成」恢复。右键组件或点「⋯」可切换五种布局、深浅色与缩放。单击托盘图标隐藏或恢复，右键可重置位置、重启和退出。桌面层异常时，勾选设置里的「使用兼容窗口」并重启。

演示区支持本机编辑。点待办右上角的「＋」新建，点标题编辑，点月历日期看当天，在托盘进入「日程、待办与草稿」。输入后停顿片刻会自动保存草稿。按 **Ctrl+S** 或「保存」提交到本机，删除后有 10 秒可撤销。演示内容可由同一会话的本机 CLI 与 MCP 读取，切勿录入真实信息。

日历视图改编自 [WinMacCalendar](third-party/WinMacCalendar/NOTICE.md)，保留原组件比例、连续圆角、农历和日历色。字体由系统提供，大字日期使用自绘数字。CLI 与 MCP 演示见 [接入手册](docs/automation.md)。

**用 Codex 或 Dot 测试演示区**　在同一 Windows 会话使用 `wcal.exe mcp serve --stdio --demo` 或 `wcal.exe system status --demo --json`。默认七个只读工具。要测试全部 18 个工具，勾选设置里的「允许 CLI 和 MCP 申请修改演示区」，申请提交后到 电脑上核对。可在托盘「自动化审批」找回稍后处理的申请。每条单独批准，重启恢复只读。Dot 需要单独连接此电脑，具体客户端实测见[验收记录](docs/acceptance.md)。

在无参数模式，点「⋯ → 选择经典 Outlook 任务清单」，核对个人账户并选择清单后点「读取待办」。若已启动经典 Outlook 但接口尚不可用，可勾选「允许激活」后刷新清单。此选项可能启动进程，仅本次窗口有效。面板只读，默认仅在内存中显示。可另选将清单加密保存在当前用户的本机目录，重新启动应用后仍需重新选择和核对。隐私或暂停状态下不会发起读取。

**编辑 Outlook**　先勾选「将所选清单的普通任务和版本加密保存在本机」，在线完整读取后，点「编辑普通任务」。支持无日期、无提醒的普通待办新增、改名、完成和恢复。每次提交前核对清单和内容。可取消并保留草稿。「已写入 Outlook」表示本机 Outlook 已读回，手机状态仍需单独核对。遇到「待核对」时先重新读取，避免重复新建。可以单独开启每分钟核对，关闭选择窗口或打开编辑器会停止轮询。实际应用仅使用隔离样例验证，真实往返由独立工具完成。

iCloud 入口也在无参数模式的设置中。输入 Apple 账户与 App 专用密码，选择适用地区后点「查找日历」，勾选日历并读取。连接仅在当前窗口有效。关闭后，桌面保留上次读取的内容。重新连接、改变勾选范围或读取失败会清空这部分日程。读取窗口按原因汇总跳过的项目，超出读取范围的日期会在详情里提示。

**编辑 iCloud**　勾选「将所选日历的日程原件加密保存在本机」，读取后打开「编辑普通日程」。要新建，请先勾选要显示的日历并确认其中一本作为默认日历。现有日程留在原来的日历，可修改标题、时间、全天、地点和备注。邀请、提醒、重复系列等复杂项目无法编辑。写入前逐项确认，等待服务端读回。结果待核对时请重新读取，切勿再新建一条。可另选每两分钟只读核对，编辑期间暂停。关闭窗口结束连接，取消勾选会保留已有的加密副本。此编辑入口用隔离服务测试，真机结果见[验收记录](docs/acceptance.md)。

**只读共享给本机助手**　账户模式默认关闭自动化。完成加密读取后，保留来源窗口，在设置或托盘点「自动化权限」。只勾选允许助手看到的日历与清单，按需开启地点和备注，再点「应用选择」。先用 `wcal.exe system status --json` 核对模式和工具。授权会影响同一 Windows 用户下的程序，查询结果可能进入对话。可以随时点「撤销全部」。详情见[接入手册](docs/automation.md)。

**本机预览包**　在仓库根目录运行 `pwsh -NoProfile -File scripts/New-Preview.ps1`。解压生成的 Windows x64 ZIP，双击 `Start-Demo.cmd` 进入演示，或运行 `WindowsCalendar.exe` 进入账户模式。需要 .NET 10 桌面运行时 x64。不会创建标签或上传产物。

## 🗺️ 阅读顺序

| 想做什么 | 入口 |
|---|---|
| 下一轮开始写代码，或恢复上次进度 | [开发交接与第一批任务](docs/HANDOFF.md) · [仓库协作约定](AGENTS.md) |
| 了解桌面、托盘、设置和版本范围 | [开发方案 2.0](docs/development-plan.md) · [离线阅读版源码](docs/development-plan.html) |
| 实现本地缓存和两路同步 | [数据与同步约定](docs/sync-contracts.md) · [术语表](GLOSSARY.md) |
| 交给 Codex 或 Dot 管理日程和待办 | [给助手的使用说明](docs/agent-usage.md) · [MCP 和 CLI 接入手册](docs/automation.md) · [18 个工具](contracts/v1/tools.json) · [示例集](contracts/v1/examples.json) |
| 判断上游哪些文件可以复用 | [开源项目评估与源码定位](docs/github-reuse-assessment.md) |
| 开发更新器、在 Windows 本地打包 | [本地发布与 GitHub 更新](docs/release.md) |
| 复现实验，区分已验证和待验证的功能 | [验收清单与证据](docs/acceptance.md) |

下载仓库后，直接在浏览器打开 `docs/development-plan.html` 可离线阅读并操作虚构示例。开发进度以 `docs/HANDOFF.md` 和实际提交为准。

## 🎯 第一版的使用方式

- 在桌面选择多本 iCloud 日历。新建时优先使用已绑定的「工作」日历，也可以临时改选。
- Windows 端通过经典 Outlook 的任务文件夹访问个人待办。iPhone 继续使用系统「提醒事项」中同一 Outlook 账户的清单。
- 从托盘控制显示、暂停、同步、设置、检查更新、重启和退出。隐藏面板后仍能在托盘找回。
- 通过本机 MCP 或 CLI 从 Codex 和 Dot 发起查询与修改。写入前先核对目标和权限，客户端共享同一份数据。
- 开发进度保存在 GitHub。发布包由维护者在 Windows 本地构建，应用只从本仓库的稳定版 Release 匿名获取更新。

示例日历名和示意内容仅用于说明。仓库不提供任何个人数据、账户配置、签名私钥或授权令牌。

## 🧪 当前可以验证的内容

在仓库根目录运行下列命令，使用 PowerShell 7.5 或更高版本离线检查输入和输出契约。预期通过 47 项。不会注册 MCP、启动 Outlook、登录账户或修改记录。

```powershell
pwsh -NoProfile -File .\contracts\v1\Test-Contracts.ps1
```
