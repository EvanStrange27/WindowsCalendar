# WindowsCalendar 协作约定

_接手时先读 [开发交接](docs/HANDOFF.md)，再对照 [验收清单](docs/acceptance.md) 决定下一项工作。_

---

## 🧭 开始开发

1. 检查 `git status -sb`、`git remote -v` 和 `git log -5 --oneline`。核对远端为 `EvanStrange27/WindowsCalendar`，比较远端默认分支与当前分支。保留未提交的用户改动。新功能分支用 `codex/` 前缀。
2. 默认使用中文沟通。已有决定见 [方案](docs/development-plan.md)。待办走经典 Outlook 本地任务接口，日程走 iCloud CalDAV。不要重新引入 Microsoft Graph 注册、云端中转或额外手机 App。
3. 首先使用虚构数据和隔离目录。真实账户写入只限用户明确同意的测试范围，按已确认的目标和测试条目标识操作。不要读取邮件正文、发出邀请、退出用户的 Outlook 或修改系统网络策略。
4. 开源参考先读 [复用清单](docs/github-reuse-assessment.md)。按固定提交选择性引入，记录原文件和许可。不要同步上游的工作流、未获授权的字体或现成账号配置。
5. [MCP 和 CLI](docs/automation.md) 都属于首版。桌面、CLI、MCP 共用一份业务逻辑与唯一写入者。改接口时先更新 [v1 契约](contracts/v1/tools.json)、结果结构和样例，执行 `pwsh -NoProfile -File .\contracts\v1\Test-Contracts.ps1`。另做运行时测试，契约检查不能替代双端实测。

## 💾 保存进度

- 每完成一个可验证的小步骤，记录改动、实际执行的命令和结果、尚未验证的内容以及下一步。更新 `docs/HANDOFF.md`，真机结果写进 `docs/acceptance.md`。用提交主题或上一个已推送提交定位进度，避免在文件里预填自身提交哈希。
- 提交前检查 `git diff --cached --check` 和实际暂存内容。公开仓库只提交源码、说明和脱敏样例。检查作者邮箱、补丁、二进制及其历史。使用 GitHub 的 noreply 地址，避免提交账户、真实记录、设备路径、截图、配置导出、日志、令牌和签名材料。
- 用户要求将开发进度备份到 GitHub。将本轮相关变更提交并推送**当前工作分支**，用 `git ls-remote` 对照 `git rev-parse HEAD`。交接时给出远端分支、提交链接和未完成项。推送失败要明确说明，不能仅报告本地提交。不要强推，也不要批量推送本地分支和标签。
- 任务涉及产品或同步约定时，更新相关 Markdown 与离线阅读版。离线版使用 Node.js 24 和 marked 17.0.5 生成。在隔离的工具目录安装依赖后，以 NODE_PATH 指向该目录的 node_modules，运行 `node scripts/Build-Docs.cjs`。默认测试不得依赖真实邮箱、Apple 账户或网络。

## 📦 发布版本

代码备份和正式发布分开。用户要求发版时，按 [本地发布流程](docs/release.md) 执行。在本机生成 Windows x64 候选包、测试、核对版本和标签、上传 Release 草稿、下载复验，通过后再发布。**不使用 GitHub Actions 打包或自动发布。** 仅修改文档或保存进度时不打版本标签，不发布空包。
