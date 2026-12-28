# Windows 本地打包与 GitHub 更新

_Windows x64 自包含 ZIP · [主方案](development-plan.md) · [更新故障演练](acceptance.md)_

---

**用户从托盘或设置页检查更新，维护者在自己的 Windows 电脑上构建发布包。** GitHub 保存开发提交、版本标签和 Release 资产。仓库不配置 Actions 构建、自动打包、定时发布或推送触发发布。v0.1.3 及以前手动解压安装。自 v0.1.4 起可在应用内确认下载和安装更高的正式版。可执行文件没有 Authenticode 签名。

**从 P6.19 起，同一候选版本发布前最多验收一轮。** 正式包在下载草稿后统一验收。本机预览用一次打包命令完成验证。无需事先单独跑构建测试，也不在发布后重新下载和重复演练。应用内的手动检查更新和用户自行验签功能保持不变。

## v1.0.1 正式版

2026-12-28 从 [2232a74](https://github.com/EvanStrange27/WindowsCalendar/commit/2232a7482f2f8caff4707c6e6384aadbd93c9156) 在 Windows 本机构建，下载草稿验收一次通过，原样发布为 [Latest](https://github.com/EvanStrange27/WindowsCalendar/releases/tag/v1.0.1)。运行包共 77,386,664 字节，SHA-256 为 `7936602C92799158A07CAD0464BC241C276A0B0AF8176AC232D926A7F47D5B67`。本机从 v1.0.0 原位升级并验证跨重启 MCP 连接。详见[验收记录](acceptance.md)。

从 v1.0.0 升级时保留本机加密操作记录。连接原账户、原日历后，应用会自动核对尚未收到确认的日程。可以保持日程详情打开。遇到版本冲突时点「核对修改」。跨日历移动要同时保留原日历和目标日历。备份时保留原始数据库和草稿，避免删除数据或重复提交。

## v1.0.0 正式版

2026-12-28 从 [34703da](https://github.com/EvanStrange27/WindowsCalendar/commit/34703dab13a8f6aa3c29e6f819b2d3b60d4ef2b3) 本机构建，草稿验收一次通过。原样发布为 Latest。运行包 SHA-256 为 `48A22097A84C3212AA554E1E2BE38B9B04FB4E9A1A8841FBF82E35741D392DDB`。本机从上一版预览升级，保留既有客户端，已验证同一条 MCP 连接可以在重启后继续查询。

[发行页](https://github.com/EvanStrange27/WindowsCalendar/releases/tag/v1.0.0)提供 Windows x64 自包含包、源码、摘要和签名清单。更新助手由本次下载并验签的包提供。v0.1.4 和 v0.1.5 确认框可能仍提醒断开 MCP，正常的 Codex 连接可以保留。更新时 WindowsCalendar 短暂离线，重连后新的 MCP 进程会加载新版。详见[验收记录](acceptance.md)。

## v0.1.5 正式版

[正式发行页](https://github.com/EvanStrange27/WindowsCalendar/releases/tag/v0.1.5) 对应提交 `189dd53`。发布包及源码与标签一致。源码快照中的 Codex 检查脚本仍预期 20 个演示工具。复核 Codex 接入请使用 `ce8f4f1` 或之后的外部测试脚本，按实际权限逐项核对。本轮单次验收、定点补验与更新结果见[验收记录](acceptance.md)。

### 依赖核对

在 Windows x64 主机核对固定的 .NET 与 Python 依赖。执行 `Prepare-Packages.ps1` 和 `Prepare-Packages.ps1 -Runtime` 校验两个离线源，并在隔离的 Python 环境执行 `pip check`。按锁定版本查询 [OSV](https://google.github.io/osv.dev/post-v1-querybatch/) 和 [NuGet 漏洞公告](https://learn.microsoft.com/en-us/nuget/concepts/auditing-packages)，记录本轮检查时间与命中情况。包内保留 WinMacCalendar、PyiCloud 和存储依赖各自的许可与声明，见 `third-party` 目录。用户指定正式发布的这一轮，使用通过下述验收的同一份正式包原位更新本机，保留备份和独立用户目录。

## Windows 本机预览

### 每轮开发结束时更新运行中的预览

1. 用 `Get-Process` 确认运行路径与完整产品版本，用 `wcal.exe system status --json` 核对账户模式与权限。演示模式使用对应的 `--demo` 参数。记录面板可见性、隐私或暂停状态，不读取记录内容。
2. 对照最近一次程序改动和已验证预览的提交号。若本轮程序有变化，从干净的源码提交运行 `pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex`。仅补充文档时复用已验证的独立预览包。用 `Get-FileHash` 对照 ZIP 校验值，按包内清单核对待安装文件和旧版安装目录。短版本号可能相同。
3. 在本机保留旧包和需替换程序文件的可回退副本。核对当前编辑、审批与文件占用情况，从 WindowsCalendar 设置正常退出。确认旧实例退出后仅更新已核对的程序文件，逐个比对新包。保留原安装位置、快捷方式及独立用户目录。若更新失败，恢复已替换的程序文件并核实旧版。不要强行终止占用进程或覆盖未知文件。
4. 用原路径、原模式和 `--restart` 重启，按需加 `--settings` 核对读取状态。若已运行最新预览，直接使用应用内「重启应用」。验证单实例、完整提交号、权限和原有连接，保持用户原有的暂停或隐私设置。将脱敏结果写入交接和验收。结果记录不触发又一次打包和重启。

### 核对桌面和开发环境使用的数据

从带有包身份的启动器启动，两个进程可能看到相同的 `%LOCALAPPDATA%` 路径，却在不同目录写入文件。账户模式会在读取用户配置前检测包缓存重定向，必要时通过正在运行的资源管理器启动。验证时等待原路径的常驻进程就绪，首次启动的进程可能已正常退出。修改启动逻辑时还要在完全退出后从桌面快捷方式打开一次，核对「账户与订阅」中的选择。常驻期间双击快捷方式只验证了窗口转交。

排查旧版时，分别在桌面与原启动环境用 `GetFinalPathNameByHandle` 核对实际位置。不要仅比较文件名、进程路径或短版本号。若发现旧资料，先核对当前用户、连接、权限及待提交操作。确认应用正常退出后，分别备份两边的资料并逐件校验。只在确认目标仅有初始布局和图标时，才可整体恢复已核实的用户目录，并保留原件。两边都有用户改动时，保留两份等待逐项核对，避免覆盖数据库、拼接登录状态或重放队列。真实资料始终留在本机。

### 构建与隔离验证

首次在联网环境运行 `pwsh -NoProfile -File scripts/Prepare-Packages.ps1 -Download`，按固定 SHA-512 校验三个源包并放入隔离目录。已有相同包源即可离线构建。默认脚本只复核文件，发现缺失或不匹配时停止。正式发版前另行检查依赖安全公告与第三方许可。

```powershell
pwsh -NoProfile -File scripts/New-Preview.ps1
```

**从干净提交构建并验收**　下列预览命令任选一条。加 `-VerifyApps` 后，先只编译，解压刚打包的本机 ZIP 时一起核对摘要、白名单、版本与提交。在同一轮内运行离线测试、演示、暂停与重启、CLI 与 MCP 双端和模拟来源检查。桌面测试只针对解压出的程序运行一次。预览程序运行在独立的会话目录中，需要可交互的 Windows 桌面。加 `-VerifyCodex` 会启动已安装的 Codex 做隔离连接测试。默认不修改任何客户端配置。

```powershell
pwsh -NoProfile -File scripts/New-Preview.ps1 -VerifyApps -VerifyCodex
```

脚本在 Windows x64 使用本地 SDK 进行 Release 构建，禁用项目调试符号，按依赖白名单组装桌面与 CLI，复制 MPL、MIT 和 Apache 许可与声明。检查自建二进制的 x64 架构、版本、Core 程序集一致性和本机路径。来自第三方的三个托管程序集须逐一匹配固定版本源包中指定文件的 SHA-256。预览归档按暂存文件摘要核对一次。每次在 artifacts 下生成独立目录。精简预览依赖 .NET 10 桌面运行时 x64，未签名，不用于在线升级。

预览包同时包含 `Assistants.txt`。在 `-VerifyApps` 模式下将程序解压到含中文、空格和标点的子目录，并检查设置里的程序路径、参数与状态命令。使用 `-VerifyCodex` 会在隔离的 `CODEX_HOME` 中读取、复核及移除本轮创建的临时注册。

完成上述检查后，`-VerifyApps` 还会运行已核对的 `Start-Demo.cmd`。使用随机的演示会话，只识别该脚本启动的子进程。测试从它的面板线程找到托盘窗口，向这个窗口投递左键回调和两次任务栏重建通知，分别检查图标、面板可见性、二次启动和退出。不会移动鼠标、广播消息或重启资源管理器。仍需单独人工核对实际托盘操作和系统重建后的行为。

### P5.4 可选自带运行时的 Windows x64 预览

使用本机 Windows x64 SDK 10.0.405。在已有普通构建依赖的基础上，首次显式下载额外的固定版本包。之后打包时仅读隔离包源。默认构建和精简预览均不依赖这些额外包。

```powershell
pwsh -NoProfile -File scripts/Prepare-Packages.ps1 -Runtime -Download
pwsh -NoProfile -File scripts/New-Preview.ps1 -SelfContained -VerifyApps -VerifyCodex
```

不需要 Codex 验证时可去掉 `-VerifyCodex`。脚本在 Windows 本机用 [dotnet publish](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-publish) 生成以 `win-x64-standalone.zip` 结尾的样品。解压后使用同样的入口，无需额外安装 .NET。应用及自带的运行时都需随新包一起维护。

- `scripts/runtime-packages.json` 固定 10.0.16 的包名、版本和 SHA-512。初次引入时已用 [dotnet nuget verify](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-nuget-verify) 核对作者和仓库签名。仅在还原时使用 ASP.NET 包。桌面及 CLI 分发相同的 NETCore 和 Windows Desktop 运行时。三个同名的兼容程序集采用 Desktop 版本。
- 从两份已核对包的 `RuntimeList.xml` 读取允许分发的文件，验证每个文件的 SHA-256，包含本地化资源。两端的依赖名称、运行时版本、打包副本及解压内容均需匹配。许可原件与第三方声明一并复制到 `third-party/Runtime`。
- `-VerifyApps` 还在应用启动与重启后分别核对测试桌面进程和 MCP 进程实际加载的 `coreclr.dll`、`hostpolicy.dll` 来自解压目录。此项不替代无运行时的全新系统验收。没有上传 ZIP、启用自动更新或运行云端构建。

## 🏷️ 两种交付

| 场景 | 本地动作 | GitHub 上应看到什么 |
|---|---|---|
| 普通开发与交接 | 测试、提交并推送工作分支、核对 SHA，原位更新并重启本机预览，记录验收结果 | 最新源码、测试、文档和本机预览。无新标签或公开发布 |
| 明确发版 | 固定源码、打标签、本机打包、下载草稿后验收一次、手动发布同一批资产 | `vX.Y.Z` 指向同一提交，Release 有说明、运行包、源码、校验与签名 |

首版建议使用自包含 Windows x64 ZIP，免管理员安装。默认程序目录为 `%LOCALAPPDATA%\Programs\WindowsCalendar\`，便携用户可选可写目录。配置、数据库和日志统一放在 `%LOCALAPPDATA%\WindowsCalendar\`。无须用户另外安装 SDK。经典 Outlook 仍是待办同步依赖。[^1]

### 构建和资产约定

- 在 `Directory.Build.props` 设置 `VersionPrefix=X.Y.Z`。同一构建把版本及提交写入程序集信息和发布清单。CLI 和设置页显示同一版本。标签前缀固定为 `v`，按数字三段比较。
- 固定 .NET SDK、NuGet 依赖锁文件、目标 `win-x64` 和构建参数。候选包来自干净检出。WPF、COM 和 SQLite 优先采用自包含目录发布，禁用裁剪，不要求单文件。
- `scripts/New-Release.ps1` 在本机构建、签署并生成五件资产，不上传。上传草稿后由 `scripts/Test-Release.ps1 -VerifyApps` 集中验收一次。上传和公开是独立的 GitHub 操作。

| 发行资产 | 作用 |
|---|---|
| `WindowsCalendar-win-x64.zip` | 固定名称。含桌面应用、CLI 与 MCP 入口、运行时、依赖、许可和说明 |
| `WindowsCalendar-Source.zip` | 与标签匹配、可重建的软件源码、脚本及第三方声明，使用跟踪文件白名单导出，排除独立的 probes/icloud-reminders 登录验证工具 |
| `update.json` 和 `update.json.sig` | 版本、仓库、提交、架构、安装包名、字节数、SHA-256、兼容性和清单签名 |
| `SHA256SUMS.txt` | 对包、源码和清单文件逐个给出 SHA-256，供独立核对。文件自身不纳入清单 |

### 构建并在发布前验收一次

准备好前述依赖和运行时，在干净的 main 核对版本，确认 GitHub 没有同名标签或版本。签名使用当前 Windows 用户的不可导出 CNG 密钥，维护者通过 `-KeyName` 指定已有密钥。签名密钥留在 Windows 密钥存储。首版公钥已固定在验签脚本中，SPKI 的 SHA-256 为 `11883F124E0B9CF83D519FC55361CCB7F372FC749AC1E4F62EF4092CE242CD1C`。轮换前需要安排信任迁移。

```powershell
git status -sb
git push origin main
$tag = 'v' + ([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup.VersionPrefix
git tag -a $tag -m "WindowsCalendar $tag"
pwsh -NoProfile -File scripts/New-Release.ps1 -KeyName $keyName
git push origin "refs/tags/$tag"
```

每条命令通过后再继续。脚本用 `New-Preview.ps1 -Stable` 从标签对应的干净 main 锁定依赖并编译。只上传 `artifacts/stable-*/release` 目录下五件资产，保存为草稿。保留本机编译输出，用 GitHub CLI 或 API 下载这份草稿到空目录 `$download`。在同一个工作副本运行下面一条命令。[^2]

```powershell
pwsh -NoProfile -File scripts/Test-Release.ps1 -Directory $download -VerifyApps
```

此命令核对五件资产、源码标签和签名，使用本机更新校验器展开运行包，在隔离目录演练切换和重开。离线测试和桌面、托盘、CLI、MCP、Codex 验证在同一轮内执行，运行测试复用这一份已验签的程序。无需在本机候选、下载草稿、公开版之间重复运行。通过后将原草稿发布为 Latest，保留发布回执。失败时保留草稿，修复后只补验受影响部分。资产变化需核对新资产，禁止覆盖已发布的标签和二进制。

单独补验 Codex 接入时，可对同一份已验签的解压目录用 `scripts/Test-Automation.ps1 -Configuration Release -PreviewDirectory $target -ExerciseCodex`。若暂停、重启与重连尚未执行，追加 `-ExerciseLifecycle`。保留首次验收记录，记录中断点与补验结果。

独立验签时可从可信来源取得脚本，仅传 `-Directory` 校验签名、运行包及文件摘要。维护者单独使用 `-CheckSource` 时还会核对标签源码和隔离切换，不启动包内程序。这两种用法不属于额外发布步骤。签名清单只覆盖运行包。

## 🛰️ 托盘和设置中的更新

P6.27 在托盘和「设置与布局 → 软件更新」共用手动检查。只接受更高版本的稳定发行，演示不联网。点击「下载并安装」确认后，核对 GitHub 标签提交、资产大小、可用摘要和内置公钥签名。下载只访问允许的 HTTPS 主机，限制跳转、时间和字节数。可在校验前取消。

安装前保留未保存编辑和未完成审批的退出保护。已验签暂存目录中的辅助进程核对原实例、启动时间与安装位置，等原进程正常退出，持有同一单实例锁后仅替换签名清单内变化的文件。先检查能否改名，把旧文件移入同卷备份目录，再将校验过的临时文件移入原路径。现有 MCP 可以继续读取原文件。禁止改名或正在写入的文件会阻止切换。以新程序离线检查 WPF 资源并重启，替换或自检失败则回退。本流程不迁移账户数据库。以下的独立数据槽、断电恢复和联网前健康握手属于后续目标。

**查询地址**　[GitHub 最新稳定版 API](https://api.github.com/repos/EvanStrange27/WindowsCalendar/releases/latest) 与 [Release 列表](https://github.com/EvanStrange27/WindowsCalendar/releases)。仅访问公开资源，发送可辨识的 User-Agent，复用 ETag 做条件请求。下载只解析该次响应中名称精确匹配的资产。不能从 main、任意分支、源代码压缩包或网页中的最新标签推断可升级版本。[^3]

| 响应 | 显示及行为 |
|---|---|
| 200 | 检查非草稿、非预发布、严格版本格式、架构、资产名、大小、签名和版本一致性。版本相同显示已最新，较旧不自动降级 |
| 304 | 使用有效本地元数据并更新检查时间。丢失缓存时重查一次 |
| 404 | 区分仓库可访问但没有稳定版，以及仓库地址失效。无稳定版提示「暂无可安装版本」 |
| 403、429 | 根据 Retry-After 或限额重置时间退避，不反复弹窗 |
| 超时、代理故障、5xx | 保留现有版本、显示上次成功检查时间，允许重试。日程和待办照常运行 |
| 缺文件、签名错误、架构不匹配 | 拒绝安装。显示具体原因和官方发行页，不回退到执行未验证文件 |

### 下载信任和安装边界

1. 固定仓库身份、HTTPS 和允许的 GitHub 资产主机。校验每次跳转、超时、总字节数和文件名。发行说明仅按文本展示，不能包含可执行指令。不要记录带临时签名的下载 URL。
2. **建议方案**为本地签署原始 UTF-8 清单字节，使用 .NET 内置 RSA-PSS 与 SHA-256 验签。公钥随可信客户端分发，私钥由维护者在仓库外保管。密钥轮换先由旧版授权新公钥。签名流程未准备好时只提供检查与打开官方发布页，禁用应用内替换。[^4]
3. 验签后核对仓库、版本、架构、包名、大小和 SHA-256。GitHub 提供资产 `digest` 时再交叉核对。与安装包放在同一 Release 的校验文件只能辅助完整性检查，不能独立证明发布者身份。
4. 在同一磁盘的临时目录中解压。拒绝绝对路径、目录穿越、符号链接、重解析点、重复文件及超出体积限制的内容。检查产品名、版本和预期文件集合。以当前用户权限运行，失败不请求自动提权。

### P5.2 离线验签与暂存

`src/Updater` 与数据源分离，不访问 Outlook、iCloud 或账户数据库。校验器接收可信发布方公钥和单独取得的发行元数据。先对原始 UTF-8 字节执行 [RSA-PSS 验签](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.rsa.verifydata?view=net-10.0)，使用 SHA-256。成功后解析严格 JSON。未提供可信公钥时拒绝继续，不能从下载内容导入信任。

第一版清单字段为 `schema`、`repository`、`version`、`commit`、`architecture`、`name`、`bytes`、`sha256`、`minUpdater` 和 `files`。文件列表逐项包含 `path`、`bytes`、`sha256`。校验仓库、正式版本、标签提交、架构、包名、大小、可选的 GitHub 摘要与升级方向。当前限制为清单 2 MiB、包 512 MiB、4096 个文件、单文件 256 MiB、展开总量 1 GiB。

展开时只接受精确匹配的普通文件，逐项限制实际输出并核对摘要。拒绝重复路径、Windows 保留名、越界路径、链接与重解析点。暂存后核对应用二进制的架构、版本与提交。参见 [.NET 归档处理建议](https://learn.microsoft.com/en-us/dotnet/standard/io/zip-tar-best-practices)。

离线测试使用虚构输入和内存中的临时密钥，不输出签名或密钥。预览 ZIP 未签署，正式包只在草稿验收时验证发行清单和压缩文件，正式发布前不以真实安装作为测试目标。

### P5.3 隔离切换和回滚演练

`ActivationJournal` 在一个受控目录中用同一编号选择暂存程序和配套数据。调用者需先停写、验证包和副本，健康检查只能操作候选副本。独占锁保护事务，指针只含格式、编号、版本、提交和失败版本上限。写入同目录临时文件并刷盘，随后替换指针。用户内容仍在独立数据库内。

试运行前记录可回退的旧版本。遇到取消、超时、迁移异常或检查失败，恢复旧指针。进程中断后再次打开会先检查旧版及配套数据库，再恢复并阻止重试相同或更低的版本。指针损坏或旧文件缺失时停止，保留两份目录。通过检查后才提交新指针，之后不会自动恢复旧快照。

离线测试用 SQLite 在线备份创建新副本，验证草稿与中断的操作。草稿验收会选中经过校验的暂存程序和一份空白测试库，重开并核对。该模块尚未接入正式启动器，不负责停止实际宿主、迁移真实配置、签署或安装版本。

## 🧯 更新事务和回滚

建议稳定的 `WindowsCalendar.exe`、`wcal.exe` 启动入口配合 `versions/<版本>/` 与本机版本指针。MCP 注册始终指向稳定入口。更新器复制到受控临时位置运行，对宿主 PID、启动时间和安装目录做一致性核对。启动入口自身升级时要等占用它的进程释放文件，不能强杀客户端。

1. **准备。** 验证包、可用空间和写权限，取得升级锁。设置和托盘共用同一个进度。下载阶段允许取消，不中断同步。
2. **停写。** 有未保存编辑时先提示。暂停接收新提交，落盘草稿与待处理操作，标记未知写入。通知 CLI 和 MCP 暂时不可用，保留请求状态，正常断开后可重连。若无法安全停机，推迟安装。
3. **备份。** 使用 SQLite 在线备份或关闭后的完整一致快照，连同配置、队列和版本指针验证可恢复。保留上一可用程序目录。不能只复制活动数据库的主文件。[^5]
4. **切换。** 辅助进程等待原实例退出，原子更新版本指针，按原启动模式重启新实例。首次启动在隔离副本上迁移，健康检查通过之前不接收修改、不重放外部写入。检查不依赖网络或 Outlook 联机。
5. **验收。** 建议 60 秒内完成启动握手、数据库读写自检、托盘出现、IPC 版本核对、CLI 版本及模拟查询。成功才提交迁移并恢复原暂停状态。既有 MCP 连接按客户端能力重新连接，必要时告知用户重开会话。
6. **失败恢复。** 按升级日志恢复上个指针和配套数据，限制自动回滚次数，抑制同一故障版本。回滚后先对账。升级中断电时根据最后提交阶段恢复。新版本已产生真实写入后禁止直接用旧快照覆盖，先保留增量和待核对结果，再处理兼容性。

## 📚 发布依据

[^1]: Microsoft Learn。[dotnet publish](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-publish)。
[^2]: GitHub CLI。[创建草稿](https://cli.github.com/manual/gh_release_create) · [下载资产](https://cli.github.com/manual/gh_release_download) · [公开版本](https://cli.github.com/manual/gh_release_edit)。
[^3]: GitHub Docs。[最新稳定版](https://docs.github.com/en/rest/releases/releases#get-the-latest-release) · [发行资产](https://docs.github.com/en/rest/releases/assets) · [条件请求](https://docs.github.com/en/rest/using-the-rest-api/best-practices-for-using-the-rest-api)。
[^4]: Microsoft Learn。[RSA.VerifyData](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.rsa.verifydata?view=net-10.0) · [PSS 签名填充](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.rsasignaturepadding.pss?view=net-10.0)。
[^5]: Microsoft Learn。[SQLite 一致性备份](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/backup)。
