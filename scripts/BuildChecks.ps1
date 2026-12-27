# Each suite runs once. A packaged build supplies the desktop binaries from its verified extraction.
function Test-CalendarBuild {
    param([string]$Configuration, [string]$DesktopDirectory)
    pwsh -NoProfile -File "$PSScriptRoot/../contracts/v1/Test-Contracts.ps1"
    foreach ($test in 'Core.Tests','OutlookTasks.Tests','ICloud.Tests','Desktop.Tests','AccountChecks','Storage.Tests','Updater.Tests') {
        $bin = if ($test -eq 'Desktop.Tests' -and $DesktopDirectory) { $DesktopDirectory }
            else { "tests/$test/bin/$Configuration/net10.0-windows" }
        dotnet "$bin/$test.dll"
    }
}
