# iCloud 提醒事项只读验证

这个独立的 Windows 小程序验证中国大陆和美国两个 Apple 账户能否读取 iCloud 提醒事项。无需启动 WindowsCalendar 或 Outlook。它不载入桌面应用的账户、数据库或自动化授权，不注册 CLI、MCP 或后台服务，也不会进入桌面安装包。

## 使用方法

Windows x64，安装含 Tk 的 Python 3.12 和 PowerShell 7。首次从仓库根目录运行下面的命令。安装脚本在 `.tools/reminders-py` 创建虚拟环境，使用固定版本和 SHA-256 校验的 Windows x64 wheel，并执行离线检查。

```powershell
pwsh -NoProfile -File probes/icloud-reminders/Install.ps1
```

1. 双击 [Start.cmd](Start.cmd)。选择「中国大陆」或「美国」，在本机窗口填写该地区 Apple 账户的登录名和常用密码，点击「登录并验证」。此登录独立于日历使用的 App 专用密码。
2. 如果 Apple 要求确认，在受信任设备上核对这次请求。在验证窗口输入设备或短信提供的六位验证码。若 Apple 请求临时网页访问，在受信任设备上核对后自行决定。程序不代为接受条款。旧式两步验证和硬件安全密钥尚未支持。
3. 登录成功后核对地区及身份，保存本机会话，随即用不带密码的新客户端恢复会话并读取提醒事项。成功抽查后自动切换到另一个地区。若某区验证失败，仍可以手动选择另一区。
4. 再次打开时选中地区，点击「用已存会话验证」。会话过期时须重新登录。点击「清除本机会话」只删除该区的本地副本，不撤销服务器端会话。

两个账户都已登录时，可关闭原窗口，在仓库根目录运行 `.\probes\icloud-reminders\Start.cmd --recheck-saved` 依次复核。正常双击启动时没有后台查询。

## 怎样判断结果

程序最多用三条记录判断标题能否解析，不另取附件。统计只代表本次抽查。所选地区决定登录入口，实际读取路径取决于账号的提醒事项存储状态。[Apple 的升级说明](https://support.apple.com/zh-cn/102457)区分了主 iCloud 账户与附加账户。

- **CloudKit** 先请求私人数据库中的清单标识、分组与删除标记，跳过分组和已删除清单。依次查询普通清单，包含已完成项目，找到有效样本后停止。PyiCloud 按页返回记录，每页可能超过抽查条数。
- **旧版服务** 仅在 CloudKit 报告找不到数据区时核对私人及共享数据区是否存在，不查询共享区记录。确认缺少新版个人数据区且 Apple 返回旧版服务地址时，用同一个 PyiCloud 会话发起一次只读请求。旧版服务可能一次返回全部清单和提醒事项，程序只在内存中按清单标识核对样本。空清单、登录失败、网络错误和授权失败均不触发切换。

| 窗口结果 | 含义 |
| --- | --- |
| 已读到提醒事项，标题可解析 | 新客户端已用保存的会话取得有效提醒记录，至少一个标题能解析 |
| 已读到记录，尚未确认标题能正常解析 | 已取得记录，样本标题为空、占位或解码有问题 |
| 未发现个人清单、未找到可供验证的记录 | 服务已响应，本次没有可验证的提醒样本 |
| 未找到提醒事项数据区 | Apple 报告相应数据区不存在，可能尚未启用新版提醒事项 |
| 地区未核实 | 仅使用了所选地区入口，Apple 未返回可核对的地区代码 |

本工具不验证共享清单、全部字段、长期会话有效性、增量同步、手机端传播或任何写入。

## 认证和数据

[PyiCloud](https://pyicloud.readthedocs.io/en/latest/guides/compatibility/) 使用 Apple 未公开的网页服务。它在本机处理 Apple 账户密码和验证码。请仅在自己信任的电脑上使用。登录可能触发 Apple 的安全通知。会话自身可能允许访问其他 iCloud 服务，程序对提醒事项的只读限制由本地代码实施。

- 程序不保存密码或验证码。登录名、账户标识、登录令牌和 Cookie 通过 Windows 当前用户 DPAPI 加密，按地区分别写入 `%LOCALAPPDATA%\WindowsCalendar.RemindersProbe\CN.dpapi` 和 `US.dpapi`。Microsoft Store 版 Python 可能将这个目录重定向到其应用包的本地缓存。以验证窗口中的清除按钮管理会话。同一 Windows 用户运行的其他程序仍可能解密这些文件。
- 不将账号、验证码、清单名称、提醒原文或原始错误写到状态文件。该目录的 `status.json` 仅包含本次窗口的阶段、地区核对标志、服务类型、数据区与会话状态、统计数量和故障类别。它会随重新打开窗口而重置。
- 除登录、验证与网页访问授权外，客户端只允许 CloudKit 提醒事项的清单、条目及数据区查询，以及 Apple 返回的旧版服务地址上的 `GET /rd/startup`。CloudKit 查询使用 HTTP POST。程序不提供创建、编辑、完成、删除或发送邀请的操作。没有定时任务。

## 离线复验

已安装依赖后，可在仓库根目录运行以下命令。测试使用虚构账户、临时目录、真实 Windows DPAPI 和模拟 HTTP 响应，无需网络或 Apple 账户。

```powershell
.tools\reminders-py\Scripts\python.exe -I -B probes\icloud-reminders\test_probe.py
```

## 依赖和许可

通过 PyPI 安装 [PyiCloud 2026.12.4](https://github.com/timlaing/pyicloud/tree/932e90af7185d5d297e204ccb3ebb2dc8eec8654)，[MIT 许可](https://github.com/timlaing/pyicloud/blob/932e90af7185d5d297e204ccb3ebb2dc8eec8654/LICENSE)。维护时需复核上游 `pyicloud/base.py`、`session.py`、`cookie_jar.py` 和 `services/reminders/{service,_reads,_protocol}.py`。当前使用了非公开的会话构造、凭证持久化钩子和清单分页接口。升级前请重新验证只读范围、加密保存和会话恢复。

旧版读取参考 PyiCloud 1.0.0 固定提交中的 [pyicloud/base.py](https://github.com/timlaing/pyicloud/blob/332cc9fa767862480c27253233c2cfdf9f2ea0d9/pyicloud/base.py) 与 [pyicloud/services/reminders.py](https://github.com/timlaing/pyicloud/blob/332cc9fa767862480c27253233c2cfdf9f2ea0d9/pyicloud/services/reminders.py) 的服务发现和读取参数。保留[原 MIT 许可](PyiCloud-LICENSE.txt)。不安装旧版包或引入写入流程。
