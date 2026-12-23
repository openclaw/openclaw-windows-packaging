[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-ValidatedScriptSource {
    param(
        [Parameter(Mandatory)]
        [string]$Path
    )

    $tokens = $null
    $errors = $null
    [void][System.Management.Automation.Language.Parser]::ParseFile(
        $Path,
        [ref]$tokens,
        [ref]$errors
    )
    if ($errors.Count -ne 0) {
        throw "PowerShell parser errors in $Path`: $($errors -join '; ')"
    }
    return Get-Content -LiteralPath $Path -Raw
}

$upgradeSource = Get-ValidatedScriptSource (
    Join-Path $PSScriptRoot 'Test-MSIXUpgrade.ps1'
)
$storeSource = Get-ValidatedScriptSource (
    Join-Path $PSScriptRoot 'Test-MSIXStoreUpgrade.ps1'
)

if ($upgradeSource -notmatch '(?s)if \(\s*\$TransitionMode -ceq ''in-place''.*?-not \$markerContentsMatch') {
    throw 'In-place upgrade validation must require the exact baseline marker contents.'
}
if ($upgradeSource -notmatch '(?s)elseif \(\s*\$installedCandidate\.PackageFamilyName.*?or\s*\$markerExists\s*\)') {
    throw 'Identity-reset validation must reject any candidate LocalState marker.'
}

$installMatch = [regex]::Match(
    $storeSource,
    '(?ms)^function Install-StoreBaseline \{(?<body>.*?)(?=^function |^\$certificate = )'
)
if (-not $installMatch.Success) {
    throw 'Unable to locate Install-StoreBaseline.'
}
$installBody = $installMatch.Groups['body'].Value
$ownershipIndex = $installBody.IndexOf(
    '$script:testOwnsPackage = $true',
    [StringComparison]::Ordinal
)
$wingetIndex = $installBody.IndexOf(
    '& $winget.Source install',
    [StringComparison]::Ordinal
)
if ($ownershipIndex -lt 0 -or $wingetIndex -lt 0 -or $ownershipIndex -gt $wingetIndex) {
    throw 'Store package cleanup must be armed before WinGet begins installation.'
}

if ($storeSource -notmatch '(?s)finally \{\s*try \{\s*Remove-TestPackage\s*\}\s*finally \{.*?TrustedPeople') {
    throw 'Certificate cleanup must run in a nested finally after package cleanup.'
}

function New-UpgradeFixturePackage {
    param([string]$Path, [string]$Name, [string]$Publisher, [string]$Version)

    [xml]$manifest = '<Package><Identity ProcessorArchitecture="x64"/></Package>'
    $identity = $manifest.Package.Identity
    $identity.SetAttribute('Name', $Name)
    $identity.SetAttribute('Publisher', $Publisher)
    $identity.SetAttribute('Version', $Version)
    $archive = [IO.Compression.ZipFile]::Open($Path, 'Create')
    try {
        $stream = $archive.CreateEntry('AppxManifest.xml').Open()
        try {
            $manifest.Save($stream)
        }
        finally {
            $stream.Dispose()
        }
    }
    finally {
        $archive.Dispose()
    }
}

function Assert-PartialInstallCleanup {
    param(
        [string]$ScriptPath,
        [hashtable]$Arguments,
        [string]$Installer,
        [string]$Name,
        [string]$Family,
        [string]$Publisher
    )

    $fixturePackage = [pscustomobject]@{
        Name = $Name
        PackageFamilyName = $Family
        PackageFullName = "$($Name)_fixture"
    }
    $fixtureState = @{
        ExpectedInstaller = $Installer
        Registration = $null
        Removed = $null
        Attempts = 0
    }

    function Get-AppxPackage {
        [CmdletBinding()]
        param([string]$Name)
        if ($null -ne $fixtureState.Registration -and $Name -ceq $fixturePackage.Name) {
            $fixtureState.Registration
        }
    }

    function Invoke-PartialFixtureInstall {
        param([string]$Command)

        if ($Command -cne $fixtureState.ExpectedInstaller) {
            throw "Unexpected installer: $Command"
        }
        $fixtureState.Attempts++
        $fixtureState.Registration = $fixturePackage
        throw 'Simulated failure after package registration.'
    }

    function Add-AppxPackage {
        [CmdletBinding()]
        param([string]$Path)
        Invoke-PartialFixtureInstall 'Add-AppxPackage'
    }

    function Get-Command {
        [CmdletBinding()]
        param([string]$Name)
        if ($Name -cne 'winget.exe') {
            throw "Unexpected command lookup: $Name"
        }
        [pscustomobject]@{ Source = { Invoke-PartialFixtureInstall 'WinGet' } }
    }

    function Remove-AppxPackage {
        [CmdletBinding()]
        param([string]$Package)
        if (
            $null -eq $fixtureState.Registration -or
            $Package -cne $fixturePackage.PackageFullName
        ) {
            throw "Unexpected package removal: $Package"
        }
        $fixtureState.Removed = $Package
        $fixtureState.Registration = $null
    }

    function Import-Certificate {
        [CmdletBinding()]
        param([string]$FilePath, [string]$CertStoreLocation)
        [pscustomobject]@{
            Subject = $Publisher
            Thumbprint = 'FIXTURE'
        }
    }

    function Remove-Item {
        [CmdletBinding()]
        param([string]$LiteralPath, [switch]$Force)
        if ($LiteralPath -cne 'Cert:\LocalMachine\TrustedPeople\FIXTURE') {
            throw "Unexpected cleanup path: $LiteralPath"
        }
    }

    $failure = $null
    try {
        & $ScriptPath @Arguments
    }
    catch {
        $failure = $_.Exception.Message
    }
    if ($failure -cne 'Simulated failure after package registration.') {
        throw "$Installer did not propagate the simulated installation failure: $failure"
    }
    if (
        $fixtureState.Attempts -ne 1 -or
        $null -ne $fixtureState.Registration -or
        $fixtureState.Removed -cne $fixturePackage.PackageFullName
    ) {
        throw "$Installer left the partial registration or removed the wrong package."
    }
}

function Test-PartialInstallCleanup {
    $directory = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) (
        'msix-upgrade-fixture-' + [Guid]::NewGuid().ToString('N')
    )))
    try {
        $policy = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../release-policy.json') -Raw |
            ConvertFrom-Json
        $sideload = $policy.sideloadPackageIdentity
        $baselines = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'msix-upgrade-baselines.json') -Raw |
            ConvertFrom-Json
        $baseline = $baselines.baselines |
            Where-Object { $_.deliveryType -ceq 'standalone' } |
            Select-Object -First 1
        $baseline.assetName = 'baseline.msix'
        $baselinePath = Join-Path $directory.FullName $baseline.assetName
        New-UpgradeFixturePackage $baselinePath $sideload.name $sideload.publisher '1.0.0.0'
        $baseline.packageVersion = '1.0.0.0'
        $baseline.sha256 = (Get-FileHash -LiteralPath $baselinePath).Hash.ToLowerInvariant()
        $baselineManifest = Join-Path $directory.FullName 'baselines.json'
        $baselines | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $baselineManifest

        $candidate = Join-Path $directory.FullName 'candidate.msix'
        New-UpgradeFixturePackage $candidate $policy.packageIdentityName $policy.publisher '2.0.0.0'
        $certificate = Join-Path $directory.FullName 'fixture.cer'
        [IO.File]::WriteAllText($certificate, 'synthetic certificate input')
        $common = @{
            CandidatePath = $candidate
            CandidateCertificatePath = $certificate
            ExpectedCandidateVersion = '2.0.0.0'
            EvidencePath = Join-Path $directory.FullName 'evidence.json'
        }
        $localArgs = $common + @{
            BaselinesPath = $baselineManifest
            BaselinesDirectory = $directory.FullName
            BaselineAssetName = $baseline.assetName
        }
        Assert-PartialInstallCleanup `
            -ScriptPath (Join-Path $PSScriptRoot 'Test-MSIXUpgrade.ps1') `
            -Arguments $localArgs `
            -Installer 'Add-AppxPackage' `
            -Name $sideload.name `
            -Family $sideload.familyName `
            -Publisher $sideload.publisher

        $storeArgs = $common + @{ StoreProductId = 'fixture-product' }
        Assert-PartialInstallCleanup `
            -ScriptPath (Join-Path $PSScriptRoot 'Test-MSIXStoreUpgrade.ps1') `
            -Arguments $storeArgs `
            -Installer 'WinGet' `
            -Name $policy.packageIdentityName `
            -Family $policy.packageFamilyName `
            -Publisher $policy.publisher
    }
    finally {
        $directory.Delete($true)
    }
}

if ($IsWindows) {
    Test-PartialInstallCleanup
}

Write-Host 'MSIX upgrade safety regression tests passed.'
