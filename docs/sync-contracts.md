# 日程与待办的同步约定

_实现依据 · [主方案](development-plan.md) · [字段和故障验收](acceptance.md) · [自动化接口](automation.md)_

---

**同步结果要说清楚证据来自哪里。** 保存到桌面数据库、Outlook 缓存读回、iCloud 服务器读回、在手机看到变化是不同的事实。界面、CLI 和 MCP 必须给出一致的状态。

## 🧱 本机数据和写入顺序

| 存储对象 | 关键字段 | 约束 |
|---|---|---|
| 来源 | 本地 sourceId、账户绑定、远端标识、类型、能力、显示及默认标志 | 每类一个有效默认目标。名称用于展示，身份按标识判断。账户变更冻结旧队列 |
| 记录 | 本地 id、sourceId、远端定位、类型、已读基线、当前工作副本、版本、原始载荷 | 修改递增本地 version，自动化只见本地 ID。重复实例保留原始发生键 |
| 读取进度 | 来源、快照世代、增量位置、覆盖区间、上次完整读取、错误 | 完整一轮成功才更新进度。部分成功不能触发全量清除 |
| 操作流水 | operationId、requestId、目标、改动字段、基线、阶段、次数、下次执行、结果 | 同一次请求只产生一个操作。按条目串行，结果不明不得盲重发 |
| 冲突与删除 | 基线、本地草稿、外部版本、缺失原因、最后核对、恢复期限 | 删除保留短期标记。清理前确认不会被旧快照重新导入 |

1. 用户或获授权的自动化提交时检查目标、能力、版本和字段。事务内同时保存工作副本与待提交操作。提交失败不改变界面状态。网络、COM 与人工审批均在事务外执行。[^1]
2. 每个来源独立排队。待执行操作允许合并同一条目尚未发出的变更。未上传的新增紧接删除可相互抵消。删除在撤销期内不能发送。
3. 取得最新外部副本，做三方比较。写入前先持久化「正在提交」及请求身份，成功后读回原对象，再原子更新基线、定位与状态。期间发生的第二次编辑保留为下一次修改。
4. 崩溃重启时，对「正在提交」先核对是否生效。新增不能靠同标题和时间推断身份。来源确认、失败、冲突分别记录，远端导入不会再次触发写回。
5. SQLite 文件与程序分离。首版默认使用用户范围 DPAPI 对敏感字段或整条载荷加密，仅在内存中筛选明文。数据库旁文件、备份、临时文件和诊断同样纳入隐私测试。保护失败时暂停写入。

### P1.1 已验证的存储层

使用 Microsoft.Data.Sqlite.Core 和 [Windows 系统 SQLite 提供程序](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/custom-versions)。单独的文件锁限制本机写入者。每条载荷以当前用户 DPAPI 保护，绑定所属区、本地随机键和版本。数据库仅明文保留这三项索引。批量提交前先保护全部载荷，任一版本不匹配则回滚整批。不能把保护成功等同于抵御已获得同一用户权限的程序。

恢复点写入独立临时库。核对 SQLite 结构并逐条解密、解析后才替换上次副本。只读恢复接口仅提取草稿，不重放旧队列。此层尚未自动缓存真实账户数据。

### P1.2 核心队列

提交将工作副本、操作和匹配草稿的移除打包为一笔事务。相同请求只对应一个操作，内容不同则拒绝。一个来源同一时刻只派一条，按条目版本顺序领取。发送中发生重启时转待核对，阻止后续版本越过这条操作。仅在确认尚未发出的情况下退避，服从更长的服务端等待时间。同一条目的未发送新增和删除可以抵消。暂停时不派发，纯本机操作也不会进入外部队列。

### P1.3 本机演示

首次建立演示库时导入虚构日程与待办，之后按本地随机标识加载，不因重启而重新套用样例。离线演示和实际账户的目录、单实例锁及管道分别隔离。编辑区在有效输入停顿 550 毫秒后写入受保护草稿并尝试更新恢复副本。无标题的条目可以保留为草稿，时间无效时会提示修正或放弃。提交和清除对应编辑请求的草稿使用同一事务，面板的独立勾选不会清除编辑中的草稿。所有演示操作仅在本机生效。

## 📆 iCloud 日历

**P0.7 实际边界。** 桌面只读所勾选日历的快照，每次先按标识重新发现。专用密码仅在选择窗口内使用，关闭后释放连接，不持久化。默认日历须单独确认，绑定仅在本次窗口生效。支持两个地区各自的 CalDAV 主机与同区数字分片，禁止跨区转发凭据。每批最多 32 个资源，校验逐项 ETag 与完整性。只投影有明确起止的普通日程。界面显示本机时区。尚无增量、原件持久化或真实写入。

- 日期范围从本地今天前 30 天到未来第 180 天，包含首尾两天。每个跳过的资源只按遇到的首个原因计一次，分为重复或多实例、已取消、时间或时区、其他格式。数量按资源统计，不能推断影响哪一天或多少次重复。日期详情区分超范围与本次有跳过项。
- 勾选范围改变、开始新连接或读取失败时清除旧快照，不影响 Outlook。隐藏的默认日历失效时撤销默认确认，仍可读取其他有效日历。已勾选的日历消失时停止本次读取并提示重新选择，不自动改选同名日历。

**P0.9 验收工具。** 桌面仍然只读。独立验证窗口每次先按账户和集合重新发现唯一可写的「工作」，没有可输入任意标识或内容的写入口。固定一个随机 UID 和资源地址，创建用 If-None-Match，改地点前核对已展示的强 ETag 与原始时间，提交用 If-Match。遇到邀请、提醒、不同标题、重复、未知状态或其他地点即停止。只读核对不发起写入。位置和版本使用受保护的本机回执，重复启动不会生成新目标。详见 [CalDAV 资源创建与修改](https://www.rfc-editor.org/rfc/rfc4791.html#section-5.3.2)。

**P0.10 真机复核。** 手机修改普通日程后，时区组件可能带规则。判断日程重复时只检查 VEVENT 内的规则，保留 VTIMEZONE 原文。含多实例、邀请、提醒、无效时间或标识不符时仍停止试写。受限探针已在原资源验证改期与地点，不能将验证结果推及其他类型。

下表是后续目标。

**认证和发现。** 独立客户端先验证启用双重认证的 Apple 账户和 App 专用密码。密码仅在本机设置输入。通过 HTTPS 做 CalDAV 发现，读取 principal、calendar-home-set、日历 URL、显示名、颜色、资源类型和权限。支持地区差异，只允许受信任的 Apple 日历域名及标准 HTTPS 端口，跨域跳转必须先验证，拒绝明文降级。关闭 XML 外部实体，限制响应大小。[^2][^3]

| 步骤 | 处理方式 |
|---|---|
| 首次载入 | 只拉取选中来源的正文。用 `calendar-query` 枚举与过去 30 天到未来 180 天相交的记录，按 href 和 ETag 比对，用 `calendar-multiget` 获取完整资源。翻页按需扩展 |
| 后续更新 | 按集合探测 `sync-collection` 与 `sync-token`。仅在初始快照和后续增量无缺口时启用。否则按滚动窗口比对。逐项处理 207。令牌失效重建该集合，保留本地未提交改动 |
| 新建 | 在选定集合内先固定 UID 和资源路径，`PUT` 携带 `If-None-Match: *`。超时按原路径和 UID 查询。已有对象且无法证明是本次新增时停止 |
| 编辑 | 以最新完整原件为基础修改指定字段，递增必要元数据。将强 ETag 用于 `If-Match`。重新读取服务器规范化结果，核对字段和标识 |
| 删除 | 只在已验证的原集合中按版本删除。412 时转冲突。404 先排除移位、权限和范围变化。目标只读、版本不可靠时拒绝覆盖或删除 |

**时间模型。** 全天事件用两个本地日期，结束日不含在内。定时事件保留原始时区、墙钟时间和实际时刻，单独处理浮动时间。跨日和夏令时按发生地计算。重复系列以日历、UID 和原始 RECURRENCE-ID 定位，支持排除日期、单次改期和取消。展开限制时间范围及最大数量。保留 VTIMEZONE、VALARM、例外与未知属性。序列化不能无损保留时只读。[^4]

## ☑️ 经典 Outlook 任务

### 连接与识别

- 已验证独立探针通过正在运行的经典 Outlook 取得任务目录。原实验使用 .NET Framework。目标 .NET 10 需独立验证 COM 绑定，可在隔离层使用 Windows OLE `GetActiveObject`。不要照搬旧运行时专用的 `Marshal.GetActiveObject`。[^5]
- 在用户交互式桌面的专用 STA 线程上创建消息循环并调度全部 COM 调用。返回不可变数据给其他线程。固定持有事件订阅，重新连接前解绑，不跨线程共享对象。忙碌、弹窗和暂时拒绝调用均需有界重试。不能用后台线程超时来认定写入失败。[^6]
- 默认连接已运行的实例。未运行时显示「打开经典 Outlook」入口，可由用户选择以后是否自动启动。未配置、只有新版、离线、缺省目录为空分别提示。不得自建或替换 Outlook 配置文件。
- 枚举个人账户和对应 DeliveryStore。用 `Store.GetDefaultFolder(olFolderTasks)` 定位该账户的默认清单，再找同一存储中支持任务的文件夹。过滤搜索目录、邮件标记、已分派和非普通任务。多账户时禁止按序号或名称选第一项。[^7]
- 持久绑定账户、StoreID、文件夹 EntryID 和任务 EntryID。首次保存之前可能没有 EntryID，移动或重建配置后标识可能变化。遇到变化先重新发现与核对。不要把无匹配的旧操作投递给新账户。

### P0.3 可用范围

当前读者仅在本机内存内保留快照。按 [投递存储类型](https://learn.microsoft.com/en-us/office/vba/api/outlook.olexchangestoretype) 排除代理和公共目录。主、附加 Exchange 账户仍需用户核对是否为个人清单。按[各账户的连接状态](https://learn.microsoft.com/en-us/office/vba/api/outlook.account.exchangeconnectionmode) 提示断开或离线，按[分派状态](https://learn.microsoft.com/en-us/office/vba/api/outlook.oltaskownership) 过滤普通任务。GetActiveObject 不可用且同会话 Outlook 已运行时，用户可在选择器内临时允许 COM 激活并手动刷新。

| 字段 | 已实现 | 待验收 |
|---|---|---|
| 标题、完成 | 普通未分派、非重复 IPM.Task 读取 Subject、Complete，只读显示 | 与手机逐字段核验、改名、完成与恢复 |
| 截止日 | 读取 DueDate，按本地日历日显示，4501 年首日暂作无日期 | 真机无日期哨兵与跨区行为 |
| 提醒、备注、重复、分派 | 不读正文，不编辑，跳过重复与分派 | 单独验证后按能力开放 |
| 定位与版本 | 选中后复核账户、StoreID、文件夹 EntryID，按任务 EntryID 去重 | 持久身份、内容基线和写后核对 |

### P0.8 单条实机验证

仅独立验收程序可沿同一条目完成受限试验，默认构建和桌面没有此写入口。依照 [Items.Add](https://learn.microsoft.com/en-us/office/vba/api/outlook.items.add) 在核对过的任务目录创建普通待办，以 [GetItemFromID](https://learn.microsoft.com/en-us/office/vba/api/outlook.namespace.getitemfromid) 结合原存储核对身份。改名和切换 [Complete](https://learn.microsoft.com/en-us/office/vba/api/outlook.taskitem.complete) 各自独立保存，写前比较最新字段与修改时间，写后按物理标识重新读取。随机编号仅用于查重。创建回执缺失时不会根据名称接管条目。完成状态经本地缓存读回不代表手机已收到。

### 字段与证据

| 业务值 | Outlook 候选字段 | 首版保护 |
|---|---|---|
| 标题、备注 | `Subject`、`Body` | 改标题不能重写正文。富文本不能无损保留时限制备注写入 |
| 截止日期 | `DueDate` | 单独表示无日期，验证空值和特殊日期，不把无日期解释为今天 |
| 提醒 | `ReminderSet`、`ReminderTime` | 保留开关与本地时刻。与手机提醒合并、跨时区或精度丢失时按能力关闭编辑 |
| 完成与恢复 | `Complete`、`Status`、`PercentComplete`、`DateCompleted` | 优先通过受支持的单一动作修改，读回关联字段。非普通进行中状态不能随意归零 |
| 版本与定位 | `LastModificationTime`、字段快照、EntryID、StoreID | 时间戳只作线索。写前重读并比较字段，不宣称具备服务器条件写入保证 |

**读取。** 启动、重新联网、唤醒与手动刷新时先拉取。`ItemAdd`、`ItemChange`、`ItemRemove` 只作为加速信号。建议活跃时每 60 秒核对近期变化，每 15 分钟完整比对授权文件夹的标识和版本。列表很多时分批读取。批量变更可能没有逐项事件。不能按删除事件直接认定某条已删除。[^8]

**写入。** 在目标文件夹中创建新的 `IPM.Task`，只写显式字段。保存后在同一存储按 EntryID 重新定位。编辑时先核对类型与版本，修改差异字段后调用 Save。删除只处理普通未分派记录，核实原目录的删除结果。应用不触发全邮箱「全部发送和接收」，不发送任务请求、邀请或邮件。

**防重复。** 新增前持久化本地操作号。在隔离样例评估可往返的自定义属性，不能假设手机保留它。保存结果不明且无可靠关联就转「待核对」，展示候选供人工处理。重复任务默认只读，核对下一次由原账户生成后再决定是否允许勾选。

**成功语义。** Outlook 处于联机状态也可能先读到本地缓存。保存并读回相符仅记 `outlookSaved`。离线或断开时优先保留本机队列。若调用中断后本地已保存，保留回执并等邮箱同步，不重复创建。不能承诺手机端刷新时刻。

## 🔀 冲突和恢复

| 场景 | 处理 |
|---|---|
| 手机改地点、桌面改标题 | 以最新外部副本为底，只提交互不影响的标题差异，再核对两处 |
| 双方改同一字段 | 暂停该条，保留基线和两份改动。展示差异，选择保留某一版或手动合并，提交前再次查版本 |
| 一端删除、另一端修改 | 保留本机草稿，允许接受删除或明确另存。不自动复活 |
| 离线重连、超时或限流 | 已知未发出的操作按 5、15、60 秒开始退避，加入随机抖动，最大 15 分钟。遵循 Retry-After。未知写入结果只核对 |
| 无权限、无账户、来源变化 | 冻结该来源，不以空响应清空内容。恢复原绑定并对账后再继续 |
| 版本更新或机器崩溃 | 恢复数据、草稿和操作流水。未确认写入先对账。由本机生成的未上传草稿无法只靠云端重建 |

日程起止、时区与全天标志视为一组。提醒开关与时间视为一组。不能按设备时钟决定谁覆盖谁。建议日历活跃刷新 120 秒，空闲时两路降至每 5 分钟。定时参数可按实际限流与耗电测量调整。

## 📚 依据

[^1]: Microsoft Learn。[SQLite 事务](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/transactions)。
[^2]: Apple。[App 专用密码](https://support.apple.com/zh-cn/102654) · [第三方 App 的 iCloud 访问](https://support.apple.com/zh-cn/121539)。
[^3]: IETF。[服务发现](https://www.rfc-editor.org/rfc/rfc6764) · [CalDAV](https://www.rfc-editor.org/rfc/rfc4791) · [WebDAV 增量同步](https://www.rfc-editor.org/rfc/rfc6578) · [HTTP 条件请求](https://www.rfc-editor.org/rfc/rfc9110)。
[^4]: IETF。[iCalendar](https://www.rfc-editor.org/rfc/rfc5545)。
[^5]: Microsoft Learn。[Windows OLE GetActiveObject](https://learn.microsoft.com/en-us/windows/win32/api/oleauto/nf-oleauto-getactiveobject) · [.NET Framework API](https://learn.microsoft.com/en-us/dotnet/api/system.runtime.interopservices.marshal.getactiveobject?view=netframework-4.8.1)。
[^6]: Microsoft Learn。[Office 线程模型和繁忙处理](https://learn.microsoft.com/en-us/visualstudio/vsto/threading-support-in-office)。
[^7]: Microsoft Learn。[指定存储的默认文件夹](https://learn.microsoft.com/en-us/office/vba/api/outlook.store.getdefaultfolder) · [TaskItem.EntryID](https://learn.microsoft.com/en-us/office/vba/api/outlook.taskitem.entryid)。
[^8]: Microsoft Learn。[ItemAdd 在批量变更下的限制](https://learn.microsoft.com/en-us/office/vba/api/outlook.items.itemadd) · [TaskItem 成员](https://learn.microsoft.com/en-us/office/vba/api/outlook.taskitem)。
