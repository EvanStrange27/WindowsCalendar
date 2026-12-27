# Independent CPython environment; neither the desktop build nor its installer invokes this.
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$environment = Join-Path $root '.tools\reminders-py'
$python = Join-Path $environment 'Scripts\python.exe'
if (-not (Test-Path -LiteralPath $python)) {
    python -I -c "import sys,struct,tkinter; sys.exit(0 if sys.version_info[:2]==(3,12) and struct.calcsize('P')==8 else 1)"
    if ($LASTEXITCODE) { throw 'Requires Windows x64 Python 3.12 with Tk.' }
    python -I -m venv $environment
    if ($LASTEXITCODE) { throw 'Could not create the private Python environment.' }
}
& $python -I -m pip --isolated --disable-pip-version-check install --only-binary=:all: --require-hashes --index-url https://pypi.org/simple --requirement (Join-Path $PSScriptRoot 'requirements.txt')
if ($LASTEXITCODE) { throw 'Dependency installation failed.' }
& $python -I -m pip --isolated --disable-pip-version-check check
if ($LASTEXITCODE) { throw 'Dependency verification failed.' }
& $python -I -B (Join-Path $PSScriptRoot 'test_probe.py')
if ($LASTEXITCODE) { throw 'The offline probe checks failed.' }
Write-Output 'Ready. Open Start.cmd to sign in locally.'
