#requires -Version 7.5
# Windows-only local preview. No release, tag, upload, signing key or account access.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw 'Run this script in Windows x64 PowerShell.'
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
    pwsh -NoProfile -File ./scripts/Build-WindowsCalendar.ps1 -Configuration Release
    $dotnet = if (Test-Path .tools/dotnet/dotnet.exe) { (Resolve-Path .tools/dotnet/dotnet.exe).Path } else { 'dotnet' }
    $version = ([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup.VersionPrefix
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Missing three-part VersionPrefix.' }

    # Each invocation owns a fresh directory. Leave earlier samples and build products untouched.
    $run = 'preview-{0}-{1}' -f (Get-Date -Format 'yyyyMMdd-HHmmss'), [guid]::NewGuid().ToString('N').Substring(0,8)
    $work = (New-Item -ItemType Directory -Path "artifacts/$run").FullName
    $stage = (New-Item -ItemType Directory -Path "$work/WindowsCalendar").FullName
    $empty = (New-Item -ItemType Directory -Path "$work/offline").FullName
    $allowed = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $apps = [ordered]@{Desktop='WindowsCalendar'; Automation='wcal'}
    foreach ($project in $apps.Keys) {
        $app = $apps[$project]
        $output = "$work/publish/$project"
        # Rebuild without symbols so CodeView cannot disclose a developer's absolute PDB path.
        & $dotnet publish "src/$project/$project.csproj" -c Release --no-self-contained `
            --artifacts-path "$work/build" --output $output "-p:RestoreSources=$empty" `
            -p:NuGetAudit=false -p:DebugType=None -p:DebugSymbols=false

        $deps = Get-Content "$output/$app.deps.json" -Raw | ConvertFrom-Json -AsHashtable
        $files = @("$app.exe","$app.runtimeconfig.json","$app.deps.json")
        foreach ($library in $deps.libraries.Keys) {
            $name = $library.Split('/')[0]
            if ($deps.libraries[$library].type -ne 'project' -or
                $name -cnotin $app,'Core','OutlookTasks','ICloud' -or $library -cne "$name/$version") {
                throw "Unreviewed dependency $library"
            }
            $files += "$name.dll"
        }
        if ("$app.dll" -cnotin $files -or 'Core.dll' -cnotin $files) { throw "Missing $app or Core" }
        foreach ($file in $files) {
            if ($allowed.Add($file)) {
                Copy-Item -LiteralPath "$output/$file" -Destination $stage
            } elseif ((Get-FileHash "$output/$file").Hash -ne (Get-FileHash "$stage/$file").Hash) {
                throw "Desktop and CLI disagree on $file"
            }
        }
    }

    $notice = 'third-party/WinMacCalendar'
    New-Item -ItemType Directory -Path "$stage/$notice" -Force | Out-Null
    foreach ($file in 'LICENSE','NOTICE.md') {
        [void]$allowed.Add("$notice/$file")
        Copy-Item -LiteralPath "$notice/$file" -Destination "$stage/$notice"
    }
    [void]$allowed.Add('Start-Demo.cmd')
    [IO.File]::WriteAllText("$stage/Start-Demo.cmd", "@echo off`r`nsetlocal DisableDelayedExpansion`r`nstart `"`" `"%~dp0WindowsCalendar.exe`" --demo`r`n", [Text.Encoding]::ASCII)
    [void]$allowed.Add('README.txt')
    @"
WindowsCalendar $version · Windows x64 本地预览

需要 Windows 11 x64 与 .NET 10 桌面运行时（x64）。请先解压全部文件。
双击 Start-Demo.cmd 打开离线演示，仅使用虚构数据。勾选待办后可从托盘隐藏、恢复或退出。
直接打开 WindowsCalendar.exe 进入独立的账户预览模式。真实账户自动化已关闭。

保持演示面板运行，关闭隐私模式。在解压目录运行下列命令测试只读查询。
  .\wcal.exe system status --demo --json
  .\wcal.exe task list --demo --json
供本地 MCP 客户端启动的命令为 .\wcal.exe mcp serve --stdio --demo

此开发样品未经签名，不提供自动安装。桌面层等复用源码遵循 MPL-2.0。
许可和说明见 third-party/WinMacCalendar/LICENSE 与 NOTICE.md。
源码与修改见 https://github.com/EvanStrange27/WindowsCalendar/tree/codex/p0-desktop
"@ | Set-Content -LiteralPath "$stage/README.txt" -Encoding utf8BOM

    $hashes = @{}
    foreach ($item in Get-ChildItem -LiteralPath $stage -File -Recurse -Force) {
        $name = [IO.Path]::GetRelativePath($stage, $item.FullName).Replace('\','/')
        if (!$allowed.Contains($name) -or !$item.Length -or $item.LinkType) { throw "Unexpected preview file $name" }
        if ($item.Extension -in '.dll','.exe') { Assert-PreviewBinary $item.FullName }
        $text = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($item.FullName)).Replace("`0",'')
        if ($text -match '(?i)[a-z]:[\\/]+Users[\\/]' -or $text.Contains($root, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Local path in $name"
        }
        $hashes[$name] = (Get-FileHash -LiteralPath $item.FullName).Hash
    }
    if ($hashes.Count -ne $allowed.Count) { throw 'Incomplete preview' }
    if ((& "$stage/wcal.exe" --version) -ne $version) { throw 'CLI version mismatch' }

    $zip = "$work/WindowsCalendar-$version-preview-win-x64.zip"
    [IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip)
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
    $sha = (Get-FileHash -LiteralPath $zip).Hash
    "$sha  $([IO.Path]::GetFileName($zip))" | Set-Content -LiteralPath "$zip.sha256" -Encoding ascii
    [pscustomobject]@{ Archive = $zip; SHA256 = $sha; Preview = $stage }
} finally { Pop-Location }
