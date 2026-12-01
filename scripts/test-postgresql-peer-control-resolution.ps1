param([string]$ControlPath = (Join-Path $PSScriptRoot 'test-postgresql-peer-control.ps1'))
$ErrorActionPreference = 'Stop'
$control = $ControlPath
$dotnet = @(Microsoft.PowerShell.Core\Get-Command dotnet -CommandType Application -ErrorAction Stop)[0]
# Exercise the actual import assignment with a native absolute path and spaces.
# Linux rooted paths must not become relative Uris before Node startup.
$assignment = [regex]::Match((Get-Content -LiteralPath $control -Raw), '(?m)^\s*\$env:NODE_OPTIONS = .+$').Value.Trim()
if (-not $assignment) { throw 'Mock import assignment is missing.' }
$previousNodeOptions = $env:NODE_OPTIONS
try {
    $mock = Join-Path ([IO.Path]::GetTempPath()) 'haby peer controls/fetch.mjs'
    & ([scriptblock]::Create($assignment))
    if (-not $env:NODE_OPTIONS.StartsWith('--import file://', [StringComparison]::Ordinal) -or
        $env:NODE_OPTIONS.Substring(9).Contains(' ')) { throw 'Mock import must use an absolute, escaped file URI.' }
    $importUri = [Uri]::new($env:NODE_OPTIONS.Substring(9), [UriKind]::Absolute)
    if (-not $importUri.IsFile -or $importUri.LocalPath -cne $mock) { throw 'Mock import file identity changed.' }
} finally { [Environment]::SetEnvironmentVariable('NODE_OPTIONS', $previousNodeOptions) }
'Absolute native mock import URI with escaped spaces passed.'
# Exercise the real control with one and multiple Application discoveries, as on
# hosted Linux PATHs. No executable files, database or network are needed.
foreach ($count in @(1, 2)) {
    $discoveries = @($dotnet) * $count
    $lookup = {
        param([string]$Name, [string]$CommandType, [string]$ErrorAction = 'Stop')
        if ($Name -ceq 'dotnet' -and $CommandType -ceq 'Application') {
            $discoveries
        } else {
            Microsoft.PowerShell.Core\Get-Command $Name -CommandType $CommandType -ErrorAction $ErrorAction
        }
    }.GetNewClosure()
    Set-Item Function:Get-Command $lookup
    & $control
    "Default PostgreSQL peer control passed with $count Application discoveries."
}
