# 开发交接

_2026-12-26 · 方案 2.0 · 分支 `codex/p0-desktop` · [仓库首页](../README.md)_

## ▶️ 当前进度

按 [验收清单](acceptance.md) 检查实际覆盖。P0.2 已可运行桌面、托盘和演示查询。下一步 P0.3 只读 Outlook，P0.4 独立测试 iCloud。

## 📍 进度与证据

| 项目 | 截止本次交接的事实 | 对开发的影响 |
|---|---|---|
| GitHub | 目标为公开仓库 `EvanStrange27/WindowsCalendar`，默认分支 `main` | 公开文件与 Git 历史均要脱敏。进度靠小步提交与推送保存 |
| 桌面基础 | 已审阅 WinMacCalendar 的固定版本及其 MPL-2.0 许可。已引入五个源文件的全部或部分代码 | 优先复用桌面与 CalDAV 部分。先看 [文件清单](github-reuse-assessment.md) |
| Outlook 探针 | 在经典 Outlook 已配置个人账户的环境，独立 .NET Framework 探针通过 COM 找到任务文件夹。手机新增 → 电脑原位改名 → 手机看见新名并勾选 → 电脑读回完成。只有一条匹配记录 | 证明基本链路可行。探针不在仓库，需用 .NET 10 实现。电脑新建、电脑勾选、撤销、提醒、重复、删除均未实测 |
| iCloud | 需求为可多选日历，新增默认落入已绑定的「工作」 | 独立 CalDAV 客户端的认证、日历权限、读写与手机往返均待测 |
| 桌面与发布 | 已有托盘、桌面层、兼容窗口和手动检查更新 | 没有发布标签、现成安装包或下载地址。首个版本前应正常处理 Releases 为空 |
| MCP 与 CLI | 已有 18 项输入、统一结果结构、示例和离线检查，43 项契约用例通过 | 7 项演示只读运行时已验证。仍须分别验收本机 Codex 和 Dot 发起的本地任务。不要假设云端自动继承本机权限 |
| 开发环境 | 在忽略目录安装了 Windows x64 .NET SDK 10.0.405，已按微软发布元数据复核 SHA-512 | global.json 允许 10.0.4xx 系列更新补丁。可用系统 SDK 或 .tools/dotnet |

### 已定的产品选择

- 日历通过 **iCloud CalDAV**。手机待办来自 **iOS「提醒事项」里的个人 Outlook 清单**，Windows 通过经典 Outlook 的原生任务对象访问。两条路径互相独立。无需自建服务器、Microsoft Entra 应用注册、额外手机应用或迁移原数据。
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

下一轮离开工作区前执行 `git status -sb`、`git rev-parse HEAD`，再运行 `git ls-remote origin "refs/heads/$(git branch --show-current)"`。本地与远端 SHA 应一致。若未推送，交接时明确标注目前只有本机副本。
