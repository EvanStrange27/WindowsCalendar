#requires -Version 7.5
# Offline schema and documented command checks. Never starts the application.
$ErrorActionPreference='Stop'
$folder=$PSScriptRoot
$definitions = (Get-Content "$folder/tools.json" -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable -DateKind String).tools
$fixtures = Get-Content "$folder/examples.json" -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable -DateKind String
$resultSchema = Get-Content "$folder/result.schema.json" -Raw -Encoding utf8
$schemas=@{}
foreach($d in $definitions){if($schemas.ContainsKey($d.name)){throw 'duplicate tool name'};$schemas[$d.name]=ConvertTo-Json -Depth 100 -Compress -InputObject $d.inputSchema}
if($schemas.Count -ne $fixtures.validInputs.Count){throw 'incomplete coverage'}
$script:totalCases=0
function Assert-ContractExample([string]$name,[string]$schema,$example,[bool]$expect) {
    if(!$schema){ throw "No schema for $name" }
    $json=ConvertTo-Json -InputObject $example -Depth 80 -Compress
    $isValid=$json | Test-Json -Schema $schema -ErrorAction SilentlyContinue
    if ($isValid -ne $expect) {throw "Wrong validation outcome for $name with $json"}
    $script:totalCases++
}
foreach($k in $fixtures.validInputs.Keys){Assert-ContractExample $k $schemas[$k] $fixtures.validInputs[$k] $true}
foreach($ex in $fixtures.invalidInputs){Assert-ContractExample $ex[0] $schemas[$ex[0]] $ex[1] $false}
foreach($reply in $fixtures.validResults){Assert-ContractExample 'response' $resultSchema $reply $true}
foreach($reply in $fixtures.invalidResults){Assert-ContractExample 'response' $resultSchema $reply $false}
# Require the exact CLI spelling beside every MCP name, including multi-word commands.
$manual = Get-Content (Join-Path $folder '../../docs/automation.md') -Encoding utf8
$commands = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
$inMap = $false
foreach ($line in $manual) {
    if ($line.StartsWith('| MCP 工具 | CLI 子命令 |')) { $inMap = $true; continue }
    if (!$inMap) { continue }
    if (!$line.StartsWith('|')) { break }
    if ($line.StartsWith('|---')) { continue }
    $cells = $line.Split('|')
    $names = [regex]::Matches($cells[1], '`([a-z_]+)`')
    $words = [regex]::Matches($cells[2], '`([a-z ]+)`')
    if (!$names.Count -or $names.Count -ne $words.Count) { throw "Incomplete tool mapping in $line" }
    for ($i = 0; $i -lt $names.Count; $i++) {
        $commands.Add($names[$i].Groups[1].Value, $words[$i].Groups[1].Value)
    }
}
if ($commands.Count -ne $schemas.Count) { throw 'Check tool coverage in docs/automation.md' }
foreach ($name in $schemas.Keys) {
    if ($commands[$name] -cne $name.Replace('_',' ')) { throw "Check CLI spelling for $name" }
}
"Passed $totalCases JSON schema cases across $($schemas.Count) tools"
