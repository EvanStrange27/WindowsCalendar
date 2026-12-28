#requires -Version 7.5
# Local Windows packages only. No tag, upload, signing key or account access.
[CmdletBinding()]
param([switch]$VerifyApps, [switch]$VerifyCodex, [switch]$VerifyStartup, [switch]$SelfContained, [switch]$Stable)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw 'Run this script in Windows x64 PowerShell.'
}
if ($VerifyStartup -and ($Stable -or $VerifyApps -or $VerifyCodex)) {
    throw 'Use -VerifyStartup only for a targeted local preview follow-up'
}
if ($Stable) {
    $SelfContained = $true
    if ($VerifyApps -or $VerifyCodex) { throw 'Verify the signed draft once with Test-Release.ps1 -VerifyApps' }
}

function Assert-PackageBinary([string]$Library, [string]$Entry, [string]$Path) {
    # Build-WindowsCalendar verified the isolated .nupkg files against windows-packages.json.
    $name = $Library.ToLowerInvariant().Replace('/', '.') + '.nupkg'
    $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath ".tools/windows-feed/$name").Path)
    try {
        $content = $zip.GetEntry($Entry).Open()
        try { $expected = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($content)) }
        finally { $content.Dispose() }
        if ((Get-FileHash -LiteralPath $Path).Hash -ne $expected) { throw "Unverified library $Library" }
    } finally { $zip.Dispose() }
}

function Assert-PreviewBinary([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    try {
        $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            if ($pe.PEHeaders.CoffHeader.Machine -ne 'Amd64') { throw "Expected x64 binary $Path" }
            if ($Path.EndsWith('.dll')) {
                foreach ($entry in $pe.ReadDebugDirectory()) {
                    if ($entry.Type -in 'CodeView','EmbeddedPortablePdb') { throw "Debug data in $Path" }
                }
            }
        } finally { $pe.Dispose() }
    } finally { $stream.Dispose() }
}

$root = Split-Path $PSScriptRoot
Push-Location $root
try {
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = '1'
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
    $env:DOTNET_NOLOGO = '1'
    $env:NUGET_CERT_REVOCATION_MODE = 'offline'
    $buildArgs = @('-Configuration', 'Release')
    if ($Stable -or $VerifyApps -or $VerifyCodex -or $VerifyStartup) { $buildArgs += '-BuildOnly' }
    pwsh -NoProfile -File ./scripts/Build-WindowsCalendar.ps1 @buildArgs
    $dotnet = if (Test-Path .tools/dotnet/dotnet.exe) { (Resolve-Path .tools/dotnet/dotnet.exe).Path } else { 'dotnet' }
    $version = ([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup.VersionPrefix
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Missing three-part VersionPrefix.' }

    # Each invocation owns a fresh directory. Leave earlier samples and build products untouched.
    $channel = if ($Stable) { 'stable' } else { 'preview' }
    $run = "$channel-{0}-{1}" -f (Get-Date -Format 'yyyyMMdd-HHmmss'), [guid]::NewGuid().ToString('N').Substring(0,8)
    $work = (New-Item -ItemType Directory -Path "artifacts/$run").FullName
    $stage = (New-Item -ItemType Directory -Path "$work/WindowsCalendar").FullName
    $reviewed = @{
        'Microsoft.Data.Sqlite.Core/10.0.12' = 'lib/net8.0/Microsoft.Data.Sqlite.dll'
        'SQLitePCLRaw.core/2.1.12' = 'lib/netstandard2.0/SQLitePCLRaw.core.dll'
        'SQLitePCLRaw.provider.winsqlite3/2.1.11' = 'lib/netstandard2.0/SQLitePCLRaw.provider.winsqlite3.dll'
    }
    $external = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $allowed = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $publish = @('--no-self-contained')
    $runtime = $null
    $platform = 'win-x64'
    $requirement = '需要 Windows 11 x64 与 .NET 10 桌面运行时（x64）。'
    if ($SelfContained) {
        . "$PSScriptRoot/RuntimeFiles.ps1"
        $runtime = Get-PreviewRuntime $stage
        $publish = @('-r', 'win-x64', '--self-contained', 'true',
            '--source', (Resolve-Path -LiteralPath '.tools/windows-feed').Path, '--source', $runtime.Feed,
            "-p:RuntimeFrameworkVersion=$($runtime.Version)", '-p:WindowsCalendarBundleRuntime=true',
            '-p:NuGetLockFilePath=obj/preview-rid.lock.json', "-p:RestorePackagesPath=$work/packages")
        $platform = 'win-x64-standalone'
        $requirement = "需要 Windows 11 x64。已内含 .NET 桌面运行时 $($runtime.Version)，无需另装 .NET。许可见 third-party/Runtime。"
        foreach ($notice in $runtime.Notices.Keys) { [void]$allowed.Add($notice) }
    }
    $apps = [ordered]@{Desktop='WindowsCalendar'; Automation='wcal'}
    foreach ($project in $apps.Keys) {
        $app = $apps[$project]
        $output = "$work/publish/$project"
        # Rebuild without symbols so CodeView cannot disclose a developer's absolute PDB path.
        & $dotnet publish "src/$project/$project.csproj" -c Release @publish `
            --artifacts-path "$work/build" --output $output `
            -p:NuGetAudit=false -p:DebugType=None -p:DebugSymbols=false

        $deps = Get-Content "$output/$app.deps.json" -Raw | ConvertFrom-Json -AsHashtable
        $files = @("$app.exe","$app.runtimeconfig.json","$app.deps.json")
        if ($SelfContained) {
            Assert-PublishedRuntime $runtime $output $app $deps
            foreach ($file in $runtime.Files.Keys) {
                if (!$allowed.Add($file)) { continue }
                $destination = Join-Path $stage $file
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
                Copy-Item -LiteralPath (Join-Path $output $file) -Destination $destination
            }
        }
        foreach ($library in $deps.libraries.Keys) {
            $name = $library.Split('/')[0]
            if ($SelfContained -and $library -cin $runtime.Libraries) { continue }
            if ($project -eq 'Desktop' -and $deps.libraries[$library].type -eq 'package' -and
                $library -cin $reviewed.Keys) {
                $entry = $reviewed[$library]
                $target = $deps.targets[$deps.runtimeTarget.name][$library]
                if ($target.runtime.Count -ne 1 -or $entry -cnotin $target.runtime.Keys -or
                    $target.native -or $target.runtimeTargets) { throw "Unexpected assets for $library" }
                $file = [IO.Path]::GetFileName($entry)
                if (!$external.Add($file)) { throw "Duplicate library $file" }
                $files += $file
                continue
            }
            if ($deps.libraries[$library].type -ne 'project' -or
                $name -cnotin $app,'Core','OutlookTasks','ICloud','Storage','Updater' -or $library -cne "$name/$version") {
                throw "Unreviewed dependency $library"
            }
            $files += "$name.dll"
        }
        if ("$app.dll" -cnotin $files -or 'Core.dll' -cnotin $files) { throw "Missing $app or Core" }
        if ($project -eq 'Desktop' -and ('Storage.dll' -cnotin $files -or $external.Count -ne $reviewed.Count)) {
            throw 'Missing storage dependencies'
        }
        foreach ($file in $files) {
            if ($allowed.Add($file)) {
                Copy-Item -LiteralPath "$output/$file" -Destination $stage
            } elseif ((Get-FileHash "$output/$file").Hash -ne (Get-FileHash "$stage/$file").Hash) {
                throw "Desktop and CLI disagree on $file"
            }
        }
    }

    New-Item -ItemType Directory -Path "$stage/Reminders" | Out-Null
    foreach ($file in 'bridge.py','wc_session.py','wc_read.py','wc_sections.py','wc_rules.py','wc_notes.py','wc_native_note.py','wc_structured_notes.py','wc_note_objects.py','wc_note_document.py','wc_write.py','Install.ps1','requirements.txt') {
        [void]$allowed.Add("Reminders/$file")
        Copy-Item -LiteralPath "src/ICloud/Reminders/$file" -Destination "$stage/Reminders"
    }
    $notices = @{
        'third-party/PyiCloud' = @('LICENSE','NOTICE.md')
        'third-party/WinMacCalendar' = @('LICENSE','NOTICE.md')
        'third-party/Storage' = @('NOTICE.md','MIT.LICENSE','SQLitePCLRaw.LICENSE')
    }
    foreach ($notice in $notices.Keys) {
        New-Item -ItemType Directory -Path "$stage/$notice" -Force | Out-Null
        foreach ($file in $notices[$notice]) {
            [void]$allowed.Add("$notice/$file")
            Copy-Item -LiteralPath "$notice/$file" -Destination "$stage/$notice"
        }
    }
    [void]$allowed.Add('Start-Demo.cmd')
    [void]$allowed.Add('Assistants.txt')
    Get-Content -LiteralPath 'docs/Assistants.txt' -Encoding utf8 | Set-Content -LiteralPath "$stage/Assistants.txt" -Encoding utf8BOM
    [IO.File]::WriteAllText("$stage/Start-Demo.cmd", "@echo off`r`nsetlocal DisableDelayedExpansion`r`nstart `"`" `"%~dp0WindowsCalendar.exe`" --demo`r`n", [Text.Encoding]::ASCII)
    [void]$allowed.Add('README.txt')
    $readme = if ($Stable) {
        @"
WindowsCalendar $version  ·  Windows x64

$requirement

开始使用
1. 请先从托盘退出旧版 WindowsCalendar。将 WindowsCalendar-win-x64.zip 手动完整解压到一个新文件夹。
2. 双击 WindowsCalendar.exe 连接自己的账户。想先试用，可双击 Start-Demo.cmd 打开离线演示。
   演示与账户数据分开保存。演示内容可由本机助手读取，请只使用虚构数据。
3. 按 Win+D 查看组件，点「⋯」打开「设置与布局」。单击托盘图标可隐藏或恢复面板，右键菜单可退出程序。
4. 双击月历、待办或备忘录空白处打开完整窗口。可在账户模式设置中创建三个应用的桌面快捷方式。可在设置中选「月历、备忘录和双栏摘要」。

连接日历和待办
• 点「连接 iCloud 日历」，使用 Apple 账户和 App 专用密码登录，勾选日历后读取。新建时可选择任一可写日历。
• 打开已登录的经典 Outlook，点「选择经典 Outlook 任务清单」，选择个人清单并读取。新版 Outlook 不支持此连接方式。
• 如需 iCloud 提醒事项或备忘录，请在此目录用 PowerShell 7.5 运行 pwsh -NoProfile -File Reminders/Install.ps1（需 64 位 Python 3.12）。在设置中单独连接或导入本机登录。
• 各来源均可单独使用。连接信息默认按当前 Windows 用户加密保存在本机，下次打开时自动连接。
• 默认每 2 分钟刷新 iCloud，每 1 分钟刷新 Outlook。关闭来源窗口后仍会读取并保留已授权的共享。
• 日历侧栏只控制显示。同名日历会加上本机编号，CLI 和 MCP 在「自动化权限」按账户授权。
• 列表中的 ↻ 表示重复日程。可核对的 iCloud 系列能分开修改单次和整个系列，保存前请检查生效范围。
• 备忘录标题上方显示上次修改时间。单击正文网页链接打开浏览器，右键可复制、编辑或移除链接。按 Ctrl+K 可给选中文字添加链接。
• 待办「完成」页跨清单按完成时间从近到远排列。只知道日期的任务排在当天有具体时刻的任务之后。
• 备忘录可同时展开多个账户，置顶项排在前面。直接勾选清单、编辑表格并插入图片或文件。输入自动保存，关窗后继续后台提交和刷新。
• 在可编辑的日程中拖入或选择附件，可预览、另存、替换或移除。请保留原文件直到云端回读完成。
• 在「节假日与 ICS 订阅」点选 Apple 地区，单独设置颜色。中国大陆可切换节气和调整月历「休」「班」颜色。订阅日程只读，默认不与助手共享。
• 新增订阅的系统代理选项在页面底部。仅在信任代理时使用「由代理解析域名」。
• 如需编辑，请勾选加密保存并完成读取。桌面立即显示更改，在后台提交。托盘可全局同步或在 10 秒内撤销删除。日程会自动核对并恢复编辑。如有冲突，请在详情页点「核对修改」。

本机自动化
首次使用账户模式时，CLI 和 MCP 只能查看状态。完成加密读取后，可在「自动化权限」选择来源与字段。
点「应用选择」会将授权加密保存在本机，直至手动撤销。同一 Windows 用户的其他程序也可使用这些权限。
断开、暂停或进入隐私模式会暂时停止共享，重新核对原来源后恢复。即使已断开，也可点「撤销全部」清除授权。
原授权可用于新增的记录操作。请复核授权和自动批准范围。附件、桌面操作、草稿与订阅默认关闭，可按需另行授权。删除需单独授权，批准后 10 秒内可在「最近操作」撤销。
修改和删除默认逐条确认，可分别开启自动批准，同一 Windows 用户下的程序均可使用。连接步骤见 Assistants.txt。

更新和源码
本应用的可执行文件没有 Authenticode 签名。请从下方发行页下载，并按 SHA256SUMS.txt 核对压缩包。
在「软件更新」检查更高的正式版，确认后验签、安装并重启。请提前保存编辑。Codex 可保持运行，重启期间助手连接短暂不可用。
若已开启「登录 Windows 时自动启动」，请先在旧版取消勾选，再从新版重新开启。
发行页  https://github.com/EvanStrange27/WindowsCalendar/releases/tag/v$version
对应源码  https://github.com/EvanStrange27/WindowsCalendar/tree/v$version
日历组件部分源码遵循 MPL-2.0。第三方许可与说明见 third-party 目录。
"@
    } else {
        @"
WindowsCalendar $version · Windows x64 本地预览

$requirement 请先解压全部文件。
双击 Start-Demo.cmd 打开离线演示，仅使用虚构数据。点待办的加号新建，点标题展开备注和工具栏。
双击月历、待办或备忘录空白处打开完整窗口。可在账户模式设置中创建三个应用的桌面快捷方式。在设置中选「月历、备忘录和双栏摘要」。
演示日程按整个系列编辑。备忘录默认展开首个已连接账户。停笔、切换或关窗自动保存，在后台核对并提交。托盘可全局同步或在 10 秒内撤销删除。
演示记录与草稿保存在当前 Windows 用户的本机目录，关闭后仍保留。请勿录入私人内容。
直接打开 WindowsCalendar.exe 进入账户预览模式。首次仅允许状态诊断。请在「自动化权限」中选择共享范围。
在「节假日与 ICS 订阅」点选 Apple 地区，单独设置颜色。中国大陆可切换节气和调整月历「休」「班」颜色。
点「应用选择」后，当前 Windows 用户的授权加密保存在本机。点「撤销全部」可随时清除，包括断开或暂停时。
在「设置与布局」勾选「登录 Windows 时自动启动」，可为当前用户添加启动快捷方式。移动程序目录前请先取消勾选。
在「设置与布局 → 字体」选择本机字体。可将有权使用的 TTF 或 OTF 放入本地字体文件夹并重启应用。预览包不含字体文件。
按应用与账户分别勾选查询、修改、删除。账户授权包括隐藏和新增来源。备忘录查询包括未锁定的私人正文。默认逐条确认。
「自动批准 MCP 和 CLI 修改请求」和「自动批准删除请求」分别生效，同一 Windows 用户下的程序均可使用，重启后仍生效。
删除会同步到其他设备，批准后 10 秒内可在「最近操作」撤销。仅支持满足条件的普通记录。
在账户模式使用下方命令时省去 --demo。版本冲突需重读，原请求结果不明时请勿重新提交。
完成加密读取后，点日程查看详情和编辑，右键日历空白处可为所指日期新建。点待办圆圈直接完成或恢复，右键空白处选择排序方式和卡片大小。
打开已登录的经典 Outlook，首次选择任务清单并读取。下次会自动连接已记住的清单，无需输入 Outlook 密码。
可选的 iCloud 提醒事项需 64 位 Python 3.12。在解压目录用 PowerShell 7.5 运行 pwsh -NoProfile -File Reminders/Install.ps1，再到设置中导入登录或连接。新版个人清单可编辑普通提醒事项。旧版可用同一 Apple 账户的 App 专用密码启用 CalDAV 编辑。
首次连接预选可识别的个人任务清单和编辑选项。完成本机加密读取后，可编辑普通任务。点完成后立即返回，应用在后台提交并核对。
待办可按今天、计划、旗标或紧急筛选。普通 Outlook 任务可编辑截止日、提醒和优先级。右键快捷操作直接保存。在详情里可按需读取单条待办备注。
仅有开始时刻的日程可将起止时间设为相同。ICS 订阅可逐条选择系统代理，保留公网地址检查。
更换所属日历或清单时请核对原位置和目标。状态待核对时请勿再次操作。
iCloud 默认只读。选择日历并勾选加密保存，读取后可编辑普通日程。新建时可选择任一可写日历，无需修改默认设置。
列表中的 ↻ 表示重复日程。可核对的 iCloud 系列支持修改单次和整个系列，保存前请检查生效范围。可展开「跳过详情」核对未显示的项目。
请使用 Apple 账户和 App 专用密码。默认由 Windows 为当前用户加密保存连接信息，下次自动读取已选日历。
默认每 2 分钟刷新 iCloud，每 1 分钟刷新 Outlook。关闭来源窗口后继续读取，已授权的 CLI 和 MCP 仍可访问。
日历侧栏只控制显示。同名日历会加上本机编号，CLI 和 MCP 在「自动化权限」按账户授权。
可在各自窗口暂停本次连接的后台刷新或忘记连接。暂停读取和隐私模式会停止后台读取与共享。

保持演示面板运行，关闭隐私模式。在解压目录运行下列命令测试只读查询。
  .\wcal.exe system status --demo --json
  .\wcal.exe task list --demo --json
供本地 MCP 客户端启动的命令为 .\wcal.exe mcp serve --stdio --demo
从「设置与布局 → 连接 Codex 与 Dot」复制本机路径与参数。完整操作、排查与移除步骤见 Assistants.txt。
要试用 18 个工具，请在演示设置勾选「允许 CLI 和 MCP 申请修改演示区」。可分别选择自动批准修改和删除。
审批窗口可稍后处理，从「设置与布局 → 自动化」重新打开。重启后恢复只读。localSaved 仅表示离线演示已保存。
在「设置与布局 → 自动化」打开「最近操作」，用请求号前八位核对结果。来源已读回时，手机仍可能在同步。
暂停读取会断开账户连接。重启仍保留隐私、暂停和位置锁定。恢复后自动连接已记住的来源，核对通过后恢复已保存的授权。
设置可更改不透明度。开启点击穿透后，从托盘右键菜单关闭穿透或重置布局即可恢复点击。

此开发样品未经签名，不提供自动安装。桌面层等复用源码遵循 MPL-2.0。
许可和说明见 third-party/WinMacCalendar、third-party/Storage 与 third-party/PyiCloud。
源码与修改见 https://github.com/EvanStrange27/WindowsCalendar/tree/codex/p0-desktop
"@
    }
    Set-Content -LiteralPath "$stage/README.txt" -Value $readme -Encoding utf8BOM

    $hashes = @{}
    foreach ($item in Get-ChildItem -LiteralPath $stage -File -Recurse -Force) {
        $name = [IO.Path]::GetRelativePath($stage, $item.FullName).Replace('\','/')
        if (!$allowed.Contains($name) -or !$item.Length -or $item.LinkType) { throw "Unexpected package file $name" }
        if ($SelfContained -and ($runtime.Files.ContainsKey($name) -or $runtime.Notices.ContainsKey($name))) {
            $expected = if ($runtime.Files.ContainsKey($name)) { $runtime.Files[$name] } else { $runtime.Notices[$name] }
            $hashes[$name] = (Get-FileHash -LiteralPath $item.FullName).Hash
            if ($hashes[$name] -cne $expected) { throw "Changed runtime file $name" }
            continue
        } elseif ($external.Contains($name)) {
            $library = $reviewed.Keys | Where-Object { [IO.Path]::GetFileName($reviewed[$_]) -ceq $name }
            Assert-PackageBinary $library $reviewed[$library] $item.FullName
        } elseif ($item.Extension -in '.dll','.exe') { Assert-PreviewBinary $item.FullName }
        $text = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($item.FullName)).Replace("`0",'')
        if ($text -match '(?i)[a-z]:[\\/]+Users[\\/]' -or $text.Contains($root, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Local path in $name"
        }
        $hashes[$name] = (Get-FileHash -LiteralPath $item.FullName).Hash
    }
    if ($hashes.Count -ne $allowed.Count) { throw 'Incomplete package' }
    $zip = if ($Stable) { "$work/WindowsCalendar-win-x64.zip" } else { "$work/WindowsCalendar-$version-preview-$platform.zip" }
    [IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip)
    $sha = (Get-FileHash -LiteralPath $zip).Hash
    "$sha  $([IO.Path]::GetFileName($zip))" | Set-Content -LiteralPath "$zip.sha256" -Encoding ascii
    if ($VerifyApps -or $VerifyCodex -or $VerifyStartup) {
        . "$PSScriptRoot/PreviewChecks.ps1"
        Test-BuiltPreview -Zip $zip -Sha $sha -Files $hashes -Revision (git rev-parse HEAD) -AppVersion $version `
            -WithCodex:$VerifyCodex -StartupOnly:$VerifyStartup
    } elseif (!$Stable) {
        # Basic previews have no runtime pass. Check the archive here only in that mode.
        if ((& "$stage/wcal.exe" --version) -ne $version) { throw 'CLI version mismatch' }
        $archive = [IO.Compression.ZipFile]::OpenRead($zip)
        try {
            foreach ($entry in $archive.Entries) {
                $stream = $entry.Open()
                try { $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
                finally { $stream.Dispose() }
                if ($hashes[$entry.FullName] -ne $digest) { throw "ZIP verification failed for $($entry.FullName)" }
                $hashes.Remove($entry.FullName)
            }
            if ($hashes.Count) { throw 'Incomplete ZIP' }
        } finally { $archive.Dispose() }
    }
    if ($Stable) { [pscustomobject]@{ Archive = $zip; SHA256 = $sha; Stage = $stage; Files = $hashes } }
    else { [pscustomobject]@{ Archive = $zip; SHA256 = $sha; Preview = $stage } }
} finally { Pop-Location }
