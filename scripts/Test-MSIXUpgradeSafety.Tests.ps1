[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-ValidatedScriptAst {
    param(
        [Parameter(Mandatory)]
        [string]$Path
    )

    $tokens = $null
    $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile(
        $Path,
        [ref]$tokens,
        [ref]$errors
    )
    if ($errors.Count -ne 0) {
        throw "PowerShell parser errors in $Path`: $($errors -join '; ')"
    }
    return $ast
}

function Assert-CleanupArmedBeforeInstall {
    param(
        [System.Management.Automation.Language.ScriptBlockAst]$ScriptAst,
        [string]$FunctionName,
        [string]$InstallCommand
    )

    $installer = $ScriptAst.Find({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -ceq $FunctionName
    }, $false)
    if ($null -eq $installer) {
        throw "Unable to locate $FunctionName."
    }

    $ownership = $installer.Body.Find({
        param($node)
        $node -is [System.Management.Automation.Language.AssignmentStatementAst] -and
            $node.Operator -eq [System.Management.Automation.Language.TokenKind]::Equals -and
            $node.Left.Extent.Text -ceq '$script:testOwnsPackage' -and
            $node.Right.Extent.Text -ceq '$true'
    }, $true)
    $install = $installer.Body.Find({
        param($node)
        $node -is [System.Management.Automation.Language.CommandAst] -and
            $node.Extent.Text.StartsWith("$InstallCommand ", [StringComparison]::Ordinal)
    }, $true)
    if ($null -eq $ownership -or $null -eq $install -or
        $ownership.Extent.EndOffset -gt $install.Extent.StartOffset) {
        throw "$FunctionName must arm package cleanup before installation."
    }
}

$upgradeAst = Get-ValidatedScriptAst (
    Join-Path $PSScriptRoot 'Test-MSIXUpgrade.ps1'
)
$storeAst = Get-ValidatedScriptAst (
    Join-Path $PSScriptRoot 'Test-MSIXStoreUpgrade.ps1'
)
$upgradeSource = $upgradeAst.Extent.Text
$storeSource = $storeAst.Extent.Text

if ($upgradeSource -notmatch '(?s)if \(\s*\$TransitionMode -ceq ''in-place''.*?-not \$markerContentsMatch') {
    throw 'In-place upgrade validation must require the exact baseline marker contents.'
}
if ($upgradeSource -notmatch '(?s)elseif \(\s*\$installedCandidate\.PackageFamilyName.*?or\s*\$markerExists\s*\)') {
    throw 'Identity-reset validation must reject any candidate LocalState marker.'
}

Assert-CleanupArmedBeforeInstall $upgradeAst 'Install-TestPackage' 'Add-AppxPackage'
Assert-CleanupArmedBeforeInstall $storeAst 'Install-StoreBaseline' '& $winget.Source install'

if ($storeSource -notmatch '(?s)finally \{\s*try \{\s*Remove-TestPackage\s*\}\s*finally \{.*?TrustedPeople') {
    throw 'Certificate cleanup must run in a nested finally after package cleanup.'
}

Write-Host 'MSIX upgrade safety regression tests passed.'
