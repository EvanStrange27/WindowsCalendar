#requires -Version 7.5
# Opt-in, per-user PyiCloud runtime. Never writes to a system interpreter.
[CmdletBinding()]
param([string]$Python = 'python.exe')
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$homeDir = [Environment]::GetFolderPath('UserProfile')
$runtime = Join-Path $homeDir '.windowscalendar\pyicloud-2026.12.4'
$exe = Join-Path $runtime 'Scripts\python.exe'
$lock = Join-Path $PSScriptRoot 'requirements.txt'
if (!(Test-Path -LiteralPath $exe)) {
    & $Python -I -c "import sys,struct;sys.exit(0 if sys.version_info[:2]==(3,12) and struct.calcsize('P')==8 else '需要 64 位 Python 3.12。')"
    & $Python -I -m venv $runtime
}
& $exe -I -m pip --isolated --disable-pip-version-check install --only-binary=:all: --require-hashes --index-url https://pypi.org/simple --requirement $lock
& $exe -I -m pip --isolated --disable-pip-version-check check
& $exe -I -B -c "import pyicloud,sys,struct,importlib.metadata as m;sys.exit(0 if m.version('pyicloud')=='2026.12.4' and sys.version_info[:2]==(3,12) and struct.calcsize('P')==8 else 1)"
'已安装 iCloud 提醒事项组件。请在 WindowsCalendar 设置中连接账户。'
