$ErrorActionPreference = 'Stop'
function New-HabyWslcActualReceipt([object]$Inspection, [string]$OwnedId, [string]$ExpectedName, [int]$ExpectedPort) {
    # WSLC 3.0.5 wslc_schema::InspectContainer exposes Windows bindings at top-level Ports.
    # https://github.com/microsoft/WSL/blob/3.0.5/src/windows/inc/wslc_schema.h
    $bindingNode = $Inspection.Ports.'5432/tcp'
    $bindingArray = $bindingNode -is [Array]
    $binding = [object[]]@()
    if ($bindingArray) { $binding = $bindingNode }
    $storage = @($Inspection.Mounts | Where-Object Destination -CEQ '/var/lib/postgresql/data')
    $actualId = [string]$Inspection.Id
    $actualName = [string]$Inspection.Name
    $actualImage = [string]$Inspection.Config.Image
    $actualAddress = if ($binding.Count -eq 1) { [string]$binding[0].HostIp } else { '' }
    $actualPort = 0
    $validPort = $binding.Count -eq 1 -and [int]::TryParse([string]$binding[0].HostPort, [ref]$actualPort) -and
        $actualPort -ge 1 -and $actualPort -le 65535
    $actualStorageType = if ($storage.Count -eq 1) { [string]$storage[0].Type } else { '' }
    $predicateMatches = [ordered]@{
        immutableId = ($actualId -ceq $OwnedId)
        uniqueName = ($actualName.TrimStart('/') -ceq $ExpectedName)
        standardImage = ($actualImage -ceq 'postgres:17.6-alpine')
        singlePortBinding = ($bindingArray -and $binding.Length -eq 1 -and $null -ne $binding[0])
        loopbackAddress = ($actualAddress -ceq '127.0.0.1')
        selectedHostPort = ($validPort -and $actualPort -eq $ExpectedPort)
        singleDataMount = ($storage.Count -eq 1)
        temporaryStorage = ($actualStorageType -ceq 'tmpfs')
    }
    $portFieldPresence = [ordered]@{
        ports = ($null -ne $Inspection -and $null -ne $Inspection.PSObject.Properties['Ports'])
        containerPort5432 = ($null -ne $Inspection.Ports -and $null -ne $Inspection.Ports.PSObject.Properties['5432/tcp'])
        bindingArray = $bindingArray
        nonNullSingleBinding = ($binding.Count -eq 1 -and $null -ne $binding[0])
        hostIp = ($binding.Count -eq 1 -and $null -ne $binding[0] -and $null -ne $binding[0].PSObject.Properties['HostIp'])
        hostPort = ($binding.Count -eq 1 -and $null -ne $binding[0] -and $null -ne $binding[0].PSObject.Properties['HostPort'])
    }
    $addressCategory = if (-not $portFieldPresence.hostIp) { 'absent' }
        elseif ($actualAddress.Length -eq 0) { 'empty' }
        elseif ($actualAddress -ceq '127.0.0.1') { 'loopback' } else { 'other' }
    $portCategory = if (-not $portFieldPresence.hostPort) { 'absent' }
        elseif ([string]::IsNullOrEmpty([string]$binding[0].HostPort)) { 'empty' }
        elseif (-not $validPort) { 'invalid' }
        elseif ($actualPort -eq $ExpectedPort) { 'selected' } else { 'different' }
    # Persist only closed/syntax-checked fields before deciding pass/fail.
    # Unknown values never copy arbitrary inspect strings or environment.
    return [ordered]@{
        id = $(if ($actualId -cmatch '^[0-9a-f]{64}$') { $actualId } else { 'unknown' })
        name = $(if ($actualName.TrimStart('/') -cmatch '^haby-pg-test-[0-9a-f]{16}$') { $actualName.TrimStart('/') } else { 'unknown' })
        image = $(if ($predicateMatches.standardImage) { 'postgres:17.6-alpine' } else { 'unknown' })
        hostAddress = $(if ($predicateMatches.loopbackAddress) { '127.0.0.1' } else { 'unknown' })
        hostPort = $(if ($validPort) { $actualPort } else { $null })
        portBindingCount = $binding.Count
        storageType = $(if ($actualStorageType -cin @('tmpfs', 'bind', 'volume')) { $actualStorageType } else { 'unknown' })
        storageDestination = $(if ($storage.Count -eq 1) { '/var/lib/postgresql/data' } else { 'unknown' })
        dataMountCount = $storage.Count
        mappingPath = 'Ports.5432/tcp'
        portFieldPresence = $portFieldPresence
        addressCategory = $addressCategory
        portCategory = $portCategory
        matches = $predicateMatches
    }
}

function Assert-HabyWslcReceiptSerialization {
    $owned = 'a' * 64
    $name = 'haby-pg-test-0123456789abcdef'
    $sample = [pscustomobject]@{
        Id = $owned; Name = '/' + $name
        Config = [pscustomobject]@{ Image = 'postgres:17.6-alpine'; Env = @('PROTECTED-must-not-serialize') }
        HostConfig = [pscustomobject]@{ NetworkMode = 'bridge' }
        Ports = [pscustomobject]@{ '5432/tcp' = @([pscustomobject]@{ HostIp = '127.0.0.1'; HostPort = '49152' }) }
        Mounts = @([pscustomobject]@{ Destination = '/var/lib/postgresql/data'; Type = 'tmpfs'; Source = 'PROTECTED-must-not-serialize' })
    }
    $valid = New-HabyWslcActualReceipt $sample $owned $name 49152
    $envelope = [ordered]@{ source = 'synthetic'; createdId = $owned; actual = $valid
        commands = @([pscustomobject]@{ kind = 'inspect'; timeoutSeconds = 15; processId = 1; state = 'exited'
            exitCode = 0; terminated = $true; drained = $true; elapsedMilliseconds = 1 }) }
    $json = $envelope | ConvertTo-Json -Depth 8
    $roundTrip = $json | ConvertFrom-Json
    if ($json.Contains('PROTECTED') -or $roundTrip.createdId -cne $owned -or $roundTrip.actual.addressCategory -cne 'loopback' -or
        $roundTrip.actual.portCategory -cne 'selected' -or @($roundTrip.actual.matches.PSObject.Properties).Count -ne 8 -or
        @($valid.matches.Values | Where-Object { -not $_ }).Count -ne 0) { throw 'Valid isolation receipt serialization smoke failed.' }
    $sample.Id = 'PROTECTED-invalid-id'; $sample.Name = 'PROTECTED-invalid-name'; $sample.Config.Image = 'PROTECTED-invalid-image'
    $sample.Ports = $null; $sample.Mounts = @()
    $invalid = New-HabyWslcActualReceipt $sample $owned $name 49152
    $json = $invalid | ConvertTo-Json -Depth 8
    $roundTrip = $json | ConvertFrom-Json
    if ($json.Contains('PROTECTED') -or $roundTrip.id -cne 'unknown' -or $roundTrip.name -cne 'unknown' -or $roundTrip.portCategory -cne 'absent' -or
        @($roundTrip.matches.PSObject.Properties).Count -ne 8 -or $roundTrip.matches.immutableId) { throw 'Invalid isolation receipt serialization smoke failed.' }
    # A correct-looking Docker path must never act as fallback for absent WSLC Ports.
    $sample.HostConfig = [pscustomobject]@{ PortBindings = [pscustomobject]@{ '5432/tcp' = @([pscustomobject]@{ HostIp = '127.0.0.1'; HostPort = '49152' }) } }
    $dockerOnly = New-HabyWslcActualReceipt $sample $owned $name 49152
    if ($dockerOnly.matches.singlePortBinding -or $dockerOnly.matches.loopbackAddress -or $dockerOnly.matches.selectedHostPort) {
        throw 'Docker-only schema was accepted as WSLC port proof.'
    }
    foreach ($bad in @(
        [pscustomobject]@{ '5432/tcp' = @([pscustomobject]@{ HostIp = '0.0.0.0'; HostPort = '49152' }) },
        [pscustomobject]@{ '5432/tcp' = @([pscustomobject]@{ HostIp = '127.0.0.1'; HostPort = '49153' }) },
        [pscustomobject]@{ '5433/tcp' = @([pscustomobject]@{ HostIp = '127.0.0.1'; HostPort = '49152' }) },
        [pscustomobject]@{ '5432/tcp' = @([pscustomobject]@{ HostIp = '127.0.0.1'; HostPort = 'PROTECTED-invalid-port' }) },
        [pscustomobject]@{ '5432/tcp' = @([pscustomobject]@{ HostIp = '127.0.0.1'; HostPort = '65536' }) },
        [pscustomobject]@{ '5432/tcp' = [pscustomobject]@{ HostIp = '127.0.0.1'; HostPort = '49152' } },
        [pscustomobject]@{ '5432/tcp' = @([pscustomobject]@{ HostIp = '127.0.0.1'; HostPort = '49152' }, [pscustomobject]@{ HostIp = '127.0.0.1'; HostPort = '49152' }) },
        [pscustomobject]@{ '5432/tcp' = @($null) },
        [pscustomobject]@{ '5432/tcp' = @([pscustomobject]@{ HostIp = '127.0.0.1'; HostPort = '49152' }, $null) },
        [pscustomobject]@{ '5432/tcp' = @($null, [pscustomobject]@{ HostIp = '127.0.0.1'; HostPort = '49152' }) }
    )) {
        $sample.Ports = $bad
        $negative = New-HabyWslcActualReceipt $sample $owned $name 49152
        $originalNode = $bad.'5432/tcp'
        if ($originalNode -is [Array] -and $negative.portBindingCount -ne $originalNode.Length) {
            throw 'WSLC port proof changed original array cardinality.'
        }
        if ($negative.matches.singlePortBinding -and $negative.matches.loopbackAddress -and $negative.matches.selectedHostPort) {
            throw 'Invalid WSLC port proof passed strict predicates.'
        }
        if (($negative | ConvertTo-Json -Depth 8).Contains('PROTECTED')) { throw 'Invalid WSLC port proof leaked protected data.' }
    }

}
