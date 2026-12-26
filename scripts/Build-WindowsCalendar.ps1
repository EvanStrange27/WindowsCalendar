#requires -Version 7.5
[CmdletBinding()]
param([ValidateSet('Debug','Release')][string]$Configuration = 'Debug')
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
Push-Location (Split-Path $PSScriptRoot)
try {
    if (Test-Path .tools/dotnet/dotnet.exe) {
        $env:DOTNET_ROOT = (Resolve-Path .tools/dotnet).Path
        $env:Path = "$env:DOTNET_ROOT;$env:Path"
    }
    dotnet --version
    & ./scripts/Prepare-Packages.ps1
    $env:NUGET_CERT_REVOCATION_MODE = 'offline'
    dotnet restore WindowsCalendar.slnx -p:NuGetAudit=false
    dotnet build WindowsCalendar.slnx -c $Configuration --no-restore
    pwsh -NoProfile -File .\contracts\v1\Test-Contracts.ps1
    foreach ($test in 'Core.Tests','OutlookTasks.Tests','ICloud.Tests','Desktop.Tests','AccountChecks','Storage.Tests','Updater.Tests') {
        dotnet run --no-build --project "tests/$test" -c $Configuration
    }
} finally { Pop-Location }
