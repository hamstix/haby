param([string]$ControlPath = (Join-Path $PSScriptRoot 'test-postgresql-peer-control.ps1'))
$ErrorActionPreference = 'Stop'
$control = $ControlPath
$dotnet = @(Microsoft.PowerShell.Core\Get-Command dotnet -CommandType Application -ErrorAction Stop)[0]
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
