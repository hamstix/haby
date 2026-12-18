function Resolve-QualificationExecutable([string]$Name) {
    return @(Get-Command $Name -CommandType Application -ErrorAction Stop)[0].Source
}
# Owns only the process it starts. Output stays private unless explicitly selected.
function New-QualificationProcessFailure([ValidateSet('command-deadline','output-drain-deadline','owned-termination-failure')][string]$Kind,[long]$ElapsedMilliseconds) {
    $failure=if($Kind -ceq 'owned-termination-failure'){[Management.Automation.RuntimeException]::new('Owned process termination deadline exceeded.')}else{[TimeoutException]::new('Owned qualification command deadline exceeded.')}
    $failure.Data['QualificationOutcome']=$Kind
    $failure.Data['QualificationElapsedMilliseconds']=[Math]::Clamp($ElapsedMilliseconds,0L,3600000L)
    return $failure
}
function Get-QualificationProcessDiagnostic([Exception]$Failure) {
    $kind=$Failure.Data['QualificationOutcome']; $elapsed=$Failure.Data['QualificationElapsedMilliseconds']
    if($kind -is [string] -and $kind -cin @('command-deadline','output-drain-deadline','owned-termination-failure') -and
        $elapsed -is [long] -and $elapsed -ge 0 -and $elapsed -le 3600000){return [pscustomobject]@{Kind=$kind;ElapsedMilliseconds=$elapsed}}
    return [pscustomobject]@{Kind='unknown';ElapsedMilliseconds=$null}
}
function Get-QualificationApiReadyFailure($Probe, [string]$ProcessDiagnostic) {
    if($ProcessDiagnostic -cin @('command-deadline','output-drain-deadline','owned-termination-failure')){return $ProcessDiagnostic}
    if($null -eq $Probe -or $Probe.ExitCode -isnot [int] -or $Probe.ExitCode -eq 0 -or
        $Probe.Output -cne '' -or $Probe.Error -isnot [string] -or $Probe.Error.Length -gt 512){return 'unknown'}
    $line=$Probe.Error.TrimEnd("`r","`n")
    if($line -cmatch '[\r\n]'){return 'unknown'}
    switch -CaseSensitive -Regex ($line){
        '^Error response from daemon: (?:container [a-f0-9]{12,64} is not running|No such container: [a-z0-9-]+)$' {return 'container-unavailable'}
        '^Cannot connect to the Docker daemon at unix:///var/run/docker\.sock\. Is the docker daemon running\?$' {return 'runtime-unavailable'}
        '^(?:error: )?stat /etc/rancher/k3s/k3s.yaml: no such file or directory$' {return 'kubeconfig-missing'}
        '^The connection to the server 127\.0\.0\.1:6443 was refused - did you specify the right host or port\?$' {return 'local-connect-refused'}
        '^Unable to connect to the server: (?:tls:|x509:|Get "https://127\.0\.0\.1:6443/readyz": tls:) .+$' {return 'local-tls-failed'}
        '^Error from server \(ServiceUnavailable\): .+$' {return 'api-unavailable'}
        default {return 'unknown'}
    }
}
function Get-QualificationReadinessContainerState($Inspection, [string]$Run) {
    if($null -eq $Inspection -or $Inspection.ExitCode -isnot [int]){return 'unavailable'}
    if($Inspection.ExitCode -ne 0){
        if($Inspection.Output -ceq '' -and $Inspection.Error -is [string] -and $Inspection.Error.Length -le 512){
            $line=$Inspection.Error.TrimEnd("`r","`n")
            if($line -cin @("Error: No such object: $Run","Error: No such container: $Run")){return 'missing'}
        }
        return 'unavailable'
    }
    if($Inspection.Error -cne '' -or $Inspection.Output -isnot [string] -or $Inspection.Output.Length -gt 512){return 'unavailable'}
    try{$fields=ConvertFrom-Json -InputObject $Inspection.Output -NoEnumerate -ErrorAction Stop}catch{return 'unavailable'}
    if($fields -isnot [array] -or $fields.Count -ne 4 -or @($fields | Where-Object {$_ -isnot [string]}).Count -ne 0 -or
        $fields[0] -cne ('/'+$Run) -or $fields[1] -cnotmatch '^[a-f0-9]{64}$' -or $fields[2] -cne $Run){return 'unavailable'}
    if($fields[3] -cin @('running','exited')){return $fields[3]}
    return 'unavailable'
}
function Wait-QualificationOutput([Threading.Tasks.Task[]]$Tasks,[Diagnostics.Stopwatch]$Clock) {
    if(![Threading.Tasks.Task]::WaitAll($Tasks,5000)){throw (New-QualificationProcessFailure 'output-drain-deadline' $Clock.ElapsedMilliseconds)}
}
function Invoke-QualificationProcess {
    param([string]$File, [string[]]$Arguments, [int]$TimeoutSeconds = 30, [switch]$TestExecution)
    $info = [Diagnostics.ProcessStartInfo]::new()
    $controlled = $TestExecution -and $env:GITHUB_ACTIONS -eq 'true'
    if ($controlled) {
        $Arguments = @((Join-Path $PSScriptRoot 'test-execution-control.mjs'), $File) + $Arguments
        $File = Resolve-QualificationExecutable 'node'
    }
    $info.FileName = $File
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $info
    $clock=[Diagnostics.Stopwatch]::StartNew()
    try {
        if (!$process.Start()) { throw 'Process start failed.' }
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit($TimeoutSeconds * 1000)) {
            try{$process.Kill($true)}catch{
                $_.Exception.Data['QualificationOutcome']='owned-termination-failure'
                $_.Exception.Data['QualificationElapsedMilliseconds']=[Math]::Clamp($clock.ElapsedMilliseconds,0L,3600000L)
                throw
            }
            if (!$process.WaitForExit(5000)) { throw (New-QualificationProcessFailure 'owned-termination-failure' $clock.ElapsedMilliseconds) }
            throw (New-QualificationProcessFailure 'command-deadline' $clock.ElapsedMilliseconds)
        }
        Wait-QualificationOutput @($stdout,$stderr) $clock
        $output = $stdout.GetAwaiter().GetResult()
        if ($controlled -and $process.ExitCode -eq 125) {
            $pattern = '(?m)^Test control exit 125: (?:monitor-unavailable (?:peer-read (?:transport-unavailable|read-deadline|http-unavailable|response-decode|own-run-identity|run-inventory-limit|job-inventory-limit|unclassified)|reconcile reconciliation-failure)|child-exit-125|child-null-exit|child-spawn-error|wrapper-failure)\r?$'
            $first = [regex]::Match($output,$pattern)
            if ($first.Success -and !$first.NextMatch().Success) { Write-Host $first.Value.TrimEnd("`r") }
        }
        return [pscustomobject]@{ ExitCode=$process.ExitCode; Output=$output; Error=$stderr.GetAwaiter().GetResult(); ElapsedMilliseconds=[Math]::Clamp($clock.ElapsedMilliseconds,0L,3600000L) }
    } finally { $process.Dispose() }
}
