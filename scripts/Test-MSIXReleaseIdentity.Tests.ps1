[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$scriptPath = Join-Path $PSScriptRoot 'Get-MSIXReleaseIdentity.ps1'
$workflowVersionScriptPath = Join-Path $PSScriptRoot 'Get-WorkflowPackageVersion.ps1'

function Assert-Identity {
    param(
        [Parameter(Mandatory)]
        [string]$GatewayTag,

        [Parameter(Mandatory)]
        [int]$MSIXRevision,

        [Parameter(Mandatory)]
        [string]$PackageVersion,

        [Parameter(Mandatory)]
        [string]$ReleaseTag
    )

    $identity = & $scriptPath `
        -GatewayTag $GatewayTag `
        -MSIXRevision $MSIXRevision
    if ($identity.PackageVersion -ne $PackageVersion) {
        throw (
            "Expected $GatewayTag revision $MSIXRevision to produce " +
            "$PackageVersion; received $($identity.PackageVersion)."
        )
    }
    if ($identity.ReleaseTag -ne $ReleaseTag) {
        throw (
            "Expected $GatewayTag revision $MSIXRevision to produce " +
            "$ReleaseTag; received $($identity.ReleaseTag)."
        )
    }
    if ($identity.ReleaseVersion -ne $ReleaseTag.Substring(1)) {
        throw 'ReleaseVersion did not match the release tag without its v prefix.'
    }
}

function Assert-Fails {
    param(
        [Parameter(Mandatory)]
        [scriptblock]$Action,

        [Parameter(Mandatory)]
        [string]$MessagePattern
    )

    try {
        & $Action
    }
    catch {
        if ($_.Exception.Message -notmatch $MessagePattern) {
            throw (
                "Expected failure matching '$MessagePattern'; received: " +
                $_.Exception.Message
            )
        }
        return
    }

    throw "Expected failure matching '$MessagePattern', but the action succeeded."
}

Assert-Identity `
    -GatewayTag 'v2026.9.4' `
    -MSIXRevision 0 `
    -PackageVersion '2026.9.400.0' `
    -ReleaseTag 'v2026.9.4-msix.0'
Assert-Identity `
    -GatewayTag 'v2026.7.12' `
    -MSIXRevision 0 `
    -PackageVersion '2026.7.1200.0' `
    -ReleaseTag 'v2026.7.12-msix.0'
Assert-Identity `
    -GatewayTag 'v2026.7.2' `
    -MSIXRevision 0 `
    -PackageVersion '2026.7.200.0' `
    -ReleaseTag 'v2026.7.2-msix.0'
Assert-Identity `
    -GatewayTag 'v2026.7.1' `
    -MSIXRevision 1 `
    -PackageVersion '2026.7.101.0' `
    -ReleaseTag 'v2026.7.1-msix.1'
Assert-Identity `
    -GatewayTag 'v2026.7.1-2' `
    -MSIXRevision 0 `
    -PackageVersion '2026.7.120.0' `
    -ReleaseTag 'v2026.7.1-2-msix.0'
Assert-Identity `
    -GatewayTag 'v2026.7.1-2' `
    -MSIXRevision 1 `
    -PackageVersion '2026.7.121.0' `
    -ReleaseTag 'v2026.7.1-2-msix.1'

$gatewayRelease = & $scriptPath `
    -GatewayTag 'v2026.7.1' `
    -MSIXRevision 9
$gatewayCorrection = & $scriptPath `
    -GatewayTag 'v2026.7.1-2' `
    -MSIXRevision 0
$packagingCorrection = & $scriptPath `
    -GatewayTag 'v2026.7.1-2' `
    -MSIXRevision 1
$nextGatewayCorrection = & $scriptPath `
    -GatewayTag 'v2026.7.1-3' `
    -MSIXRevision 0
$nextGatewayPatch = & $scriptPath `
    -GatewayTag 'v2026.7.2' `
    -MSIXRevision 0
if (
    [version]$gatewayCorrection.PackageVersion -le
        [version]$gatewayRelease.PackageVersion -or
    [version]$packagingCorrection.PackageVersion -le
        [version]$gatewayCorrection.PackageVersion -or
    [version]$nextGatewayCorrection.PackageVersion -le
        [version]$packagingCorrection.PackageVersion -or
    [version]$nextGatewayPatch.PackageVersion -le
        [version]$nextGatewayCorrection.PackageVersion
) {
    throw 'Derived MSIX versions do not preserve release ordering.'
}

Assert-Identity -GatewayTag 'v2026.9.4-beta.1' -MSIXRevision 0 `
    -PackageVersion '2026.9.399.10' -ReleaseTag 'v2026.9.4-beta.1-msix.0'
Assert-Identity -GatewayTag 'v2026.9.4-beta.12' -MSIXRevision 3 `
    -PackageVersion '2026.9.399.123' -ReleaseTag 'v2026.9.4-beta.12-msix.3'
$precedingRebuild = & $scriptPath -GatewayTag 'v2026.9.3-9' -MSIXRevision 9
$previous = [version]$precedingRebuild.PackageVersion
if ($previous -ne [version]'2026.9.399.0') {
    throw 'Unexpected version for the final rebuild of the preceding release.'
}
foreach ($case in @(
        @('v2026.9.4-beta.1', 0), @('v2026.9.4-beta.1', 9),
        @('v2026.9.4-beta.2', 0), @('v2026.9.4-beta.2999', 9),
        @('v2026.9.4', 0), @('v2026.9.4-2', 0))) {
    $identity = & $scriptPath -GatewayTag $case[0] -MSIXRevision $case[1]
    if ([version]$identity.PackageVersion -le $previous) { throw 'Preview upgrade ordering failed.' }
    $previous = [version]$identity.PackageVersion
    $preview = $case[0] -match '-beta\.'
    if ($identity.Prerelease -ne $preview -or $identity.MakeLatest -eq $preview) {
        throw 'Incorrect GitHub publication flags.'
    }
    $null = & $workflowVersionScriptPath -RunNumber 1 -RunAttempt 1 -ReleaseVersion $identity.PackageVersion
}
foreach ($suffix in @('rc.1', 'beta.0', 'alpha.1', 'beta.01', 'beta.3000', 'beta.1+build')) {
    Assert-Fails -MessagePattern 'release tag|prerelease sequence' -Action {
        & $scriptPath -GatewayTag "v2026.9.4-$suffix" -MSIXRevision 0
    }
}
Assert-Fails -MessagePattern 'month must be between 1 and 12' -Action {
    & $scriptPath -GatewayTag 'v2026.13.1' -MSIXRevision 0
}
Assert-Fails -MessagePattern 'monthly release sequence must be between 1 and 99' -Action {
    & $scriptPath -GatewayTag 'v2026.9.0' -MSIXRevision 0
}
Assert-Fails -MessagePattern 'monthly release sequence must be between 1 and 99' -Action {
    & $scriptPath -GatewayTag 'v2026.9.100' -MSIXRevision 0
}
Assert-Fails -MessagePattern 'correction suffix must be between 2 and 9' -Action {
    & $scriptPath -GatewayTag 'v2026.9.4-1' -MSIXRevision 0
}
Assert-Fails -MessagePattern 'correction suffix must be between 2 and 9' -Action {
    & $scriptPath -GatewayTag 'v2026.9.4-10' -MSIXRevision 0
}
Assert-Fails -MessagePattern 'MSIXRevision must be between 0 and 9' -Action {
    & $scriptPath -GatewayTag 'v2026.9.4' -MSIXRevision 10
}
Assert-Identity `
    -GatewayTag 'v2026.9.99-9' `
    -MSIXRevision 9 `
    -PackageVersion '2026.9.9999.0' `
    -ReleaseTag 'v2026.9.99-9-msix.9'

$maximumIdentity = & $scriptPath `
    -GatewayTag 'v2026.9.99-9' `
    -MSIXRevision 9
$validatedMaximumVersion = & $workflowVersionScriptPath `
    -RunNumber 1 `
    -RunAttempt 1 `
    -ReleaseVersion $maximumIdentity.PackageVersion
if ($validatedMaximumVersion -ne '2026.9.9999.0') {
    throw 'The maximum derived identity did not pass workflow validation.'
}

$migrationIdentity = & $scriptPath `
    -GatewayTag 'v2026.9.4' `
    -MSIXRevision 2
if (
    $migrationIdentity.PackageVersion -cne '2026.9.402.0' -or
    [version]$migrationIdentity.PackageVersion -le [version]'2026.9.4.1001'
) {
    throw 'The Store-compatible version does not upgrade the latest legacy release.'
}

$latestSelector = Join-Path $PSScriptRoot 'Select-MSIXLatestRelease.ps1'
foreach ($case in @(
    @('v2026.11.7-msix.0', 'v2026.11.1-msix.0', $true),
    @('v2026.11.7-msix.0', 'v2026.11.8-msix.0', $false),
    @('v2026.11.10-msix.0', 'v2026.11.9-msix.0', $true),
    @('v2026.11.9-msix.0', 'v2026.11.10-msix.0', $false),
    @('v2026.11.7-msix.0', 'v2026.11.7-msix.0', $true),
    @('v2026.11.7-2-msix.0', 'v2026.11.7-msix.0', $true),
    @('v2026.11.7-msix.1', 'v2026.11.7-2-msix.0', $false),
    @('v2026.11.7-msix.1', 'v2026.11.7-msix.0', $true),
    @('v2026.12.1-msix.0', 'v2026.11.99-msix.0', $true),
    @('v2026.11.10-beta.1-msix.0', 'v2026.11.7-msix.0', $false)
)) {
    $actual = & $latestSelector -CandidateTag $case[0] -LatestTag $case[1]
    if ($actual -ne $case[2]) { throw "Incorrect Latest selection for $($case[0]) after $($case[1])." }
}
foreach ($invalid in @('unknown', 'v2026.11.7-msix.10', 'v2026.11.10-beta.1-msix.0')) {
    Assert-Fails -MessagePattern 'release tag|Latest' -Action {
        & $latestSelector -CandidateTag 'v2026.11.7-msix.0' -LatestTag $invalid
    }
}
Write-Host 'MSIX release-identity and forward-only Latest tests passed.'
