[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$sourcePath = Join-Path $PSScriptRoot 'OpenClawSource.ps1'
$workflowPath = Join-Path $PSScriptRoot 'Get-WorkflowSource.ps1'
$policyPath = Join-Path $PSScriptRoot '..\release-policy.json'
$tokens = $parseErrors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($sourcePath, [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count -ne 0 -or $ast.BeginBlock -or $ast.ProcessBlock -or
    @($ast.EndBlock.Statements | Where-Object {
            $_ -isnot [Management.Automation.Language.FunctionDefinitionAst]
        }).Count -ne 0) { throw 'The source helper must contain only valid function definitions.' }
if (@(. $sourcePath).Count -ne 0) { throw 'Dot-sourcing the helper must not produce output.' }
$commit = 'c' * 40
$version = '2026.9.4'
$tagObject = 'd' * 40
$integrity = 'sha512-' + [Convert]::ToBase64String([byte[]]::new(64))
$testRoot = Join-Path ([IO.Path]::GetTempPath()) "openclaw-source-tests-$([guid]::NewGuid().ToString('N'))"
$testCount = 0
$http = @{ Calls = [Collections.Generic.List[object]]::new(); Responses = @{} }
$originalToken = $env:GH_TOKEN

${function:Invoke-RestMethod} = {
    param($Uri, $Headers, $TimeoutSec, $OperationTimeoutSeconds, $MaximumRedirection, $ErrorAction)
    $key = if ($Uri.StartsWith('https://api.github.com/repos/openclaw/openclaw/', [StringComparison]::Ordinal)) {
        'GitHub:' + $Uri.Substring('https://api.github.com/repos/openclaw/openclaw/'.Length)
    }
    elseif ($Uri.StartsWith('https://registry.npmjs.org/openclaw/', [StringComparison]::Ordinal)) {
        'Registry:' + $Uri.Substring('https://registry.npmjs.org/openclaw/'.Length)
    }
    else { throw 'Unexpected HTTP origin.' }
    $http.Calls.Add([pscustomobject]@{
            Key = $key; Headers = $Headers; Timeout = $TimeoutSec
            OperationTimeout = $OperationTimeoutSeconds; Redirects = $MaximumRedirection; Errors = $ErrorAction
        })
    if (-not $http.Responses.ContainsKey($key)) { throw "Missing offline response: $key" }
    return $http.Responses[$key]
}.GetNewClosure()

function Assert-Equal {
    param($Actual, $Expected)
    if ($Actual -cne $Expected) { throw "Expected '$Expected', got '$Actual'." }
}

function Assert-Throws {
    param([scriptblock]$Action, [string]$Pattern)
    try { & $Action | Out-Null }
    catch {
        if ($_.Exception.Message -notmatch $Pattern) { throw "Unexpected failure: $($_.Exception.Message)" }
        return
    }
    throw "Expected failure matching '$Pattern'."
}

function Set-Package {
    param([object]$Version = $script:version, [string]$Commit = $script:commit, [string]$Name = 'openclaw')
    $json = @{ name = $Name; version = $Version } | ConvertTo-Json -Compress
    $http.Responses["GitHub:contents/package.json?ref=$Commit"] = [pscustomobject]@{
        type = 'file'; encoding = 'base64'
        content = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($json))
        download_url = 'https://untrusted.invalid/never-follow'
    }
}

function Add-Release {
    param([string]$Version = $script:version, [string]$Commit = $script:commit, [string]$Tag = $script:tagObject)
    $http.Responses["Registry:$Version"] = [pscustomobject]@{
        name = 'openclaw'; version = $Version; gitHead = $Commit
        repository = [pscustomobject]@{ type = 'git'; url = 'git+https://github.com/openclaw/openclaw.git' }
        dist = [pscustomobject]@{ integrity = $script:integrity; tarball = 'https://untrusted.invalid/never-follow' }
    }
    $http.Responses["GitHub:git/ref/tags/v$Version"] = [pscustomobject]@{
        ref = "refs/tags/v$Version"; object = [pscustomobject]@{ type = 'tag'; sha = $Tag }
    }
    $http.Responses["GitHub:git/tags/$Tag"] = [pscustomobject]@{
        sha = $Tag; tag = "v$Version"; object = [pscustomobject]@{ type = 'commit'; sha = $Commit }
        verification = [pscustomobject]@{ verified = $true; reason = 'valid' }
        url = 'https://untrusted.invalid/never-follow'
    }
    $http.Responses["GitHub:commits/$Commit"] = [pscustomobject]@{ sha = $Commit }
    Set-Package -Version $Version -Commit $Commit
}

function Invoke-Test {
    param([string]$Name, [scriptblock]$Body)
    $http.Calls.Clear()
    $http.Responses = @{ 'Registry:latest' = [pscustomobject]@{ name = 'openclaw'; version = $version } }
    Add-Release
    $script:policy = Read-OpenClawReleasePolicy $policyPath
    $script:policy.PSObject.Properties.Remove('stableVersion')
    $script:workflow = @{
        PolicyPath = $policyPath; OutputPath = Join-Path $testRoot "source-$testCount.json"
        WorkflowRunId = '123456'; PackagingCommit = 'd' * 40
        WorkflowRef = 'openclaw/openclaw-windows-packaging/.github/workflows/gateway-msix.yml@refs/heads/main'
        GitHubRef = 'refs/heads/main'; EventName = 'workflow_dispatch'
    }
    Save-Policy
    & $Body
    $script:testCount++
    Write-Host "PASS: $Name"
}

function Save-Policy {
    $workflow.PolicyPath = Join-Path $testRoot "policy-$testCount.json"
    [IO.File]::WriteAllText($workflow.PolicyPath, ($policy | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
}

New-Item -ItemType Directory -Path $testRoot | Out-Null
try {
    $env:GH_TOKEN = 'offline-test-token'
    Invoke-Test 'alpha is rejected before source lookup or snapshot creation' {
        Assert-Throws { & $workflowPath @workflow -ReleaseChannel alpha } 'ValidateSet|does not belong'
        $policy.channel = 'alpha'
        Assert-Throws { Resolve-OpenClawSource -Policy $policy } 'stable or beta'
        Assert-Throws {
            Get-OpenClawBuildRoute -WorkflowRef $workflow.WorkflowRef -GitHubRef $workflow.GitHubRef `
                -EventName $workflow.EventName -SigningMode official -Channel alpha
        } 'channel is unsupported'
        Assert-Equal $http.Calls.Count 0
        Assert-Equal (Test-Path $workflow.OutputPath) $false
    }
    foreach ($previewChannel in @('beta')) {
        foreach ($mode in @('unsigned', 'test', 'official')) {
            Invoke-Test "$previewChannel $mode resolves and replays immutable preview provenance" {
                $previewVersion = "2026.9.5-$previewChannel.12"
                Add-Release $previewVersion ('a' * 40) ('b' * 40)
                $http.Responses["Registry:$previewChannel"] = [pscustomobject]@{ name = 'openclaw'; version = $previewVersion }
                $source = & $workflowPath @workflow -ReleaseChannel $previewChannel -SigningMode $mode
                Assert-Equal $source.channel $previewChannel
                Assert-Equal $source.releaseChannel $previewChannel
                Assert-Equal $source.buildRoute 'read-only'
                Assert-Equal $source.releaseTag "v$previewVersion"
                Assert-Equal $source.resolvedCommit ('a' * 40)
                Assert-Equal $source.registryIntegrity $integrity
                Assert-Equal @($http.Calls | Where-Object Key -eq 'Registry:latest').Count 0
                $http.Responses.Clear()
                $http.Calls.Clear()
                $replayed = & $workflowPath @workflow -ReleaseChannel $previewChannel -SigningMode $mode -ReuseSnapshot
                Assert-Equal $replayed.packageVersion $previewVersion
                Assert-Throws { & $workflowPath @workflow -SigningMode $mode -ReuseSnapshot } 'packageVersion|channel'
                Assert-Equal $http.Calls.Count 0
            }
        }
        Invoke-Test "$previewChannel exact version selects both payload and release identity" {
            $previewVersion = "2026.9.5-$previewChannel.1"
            Add-Release $previewVersion
            $source = & $workflowPath @workflow -ReleaseChannel $previewChannel -SigningMode official `
                -GatewayVersion $previewVersion -Ref $commit
            Assert-Equal $source.requestedRef $previewVersion
            Assert-Equal $source.releaseTag "v$previewVersion"
            Assert-Equal ($null -eq $source.PSObject.Properties['releaseIdentitySource']) $true
            $http.Calls.Clear()
            Assert-Throws {
                & $workflowPath @workflow -ReleaseChannel $previewChannel -SigningMode official `
                    -GatewayVersion $previewVersion -Ref ('a' * 40) -ReuseSnapshot
            } 'does not match the captured GatewayVersion'
            Assert-Equal $http.Calls.Count 0
        }
        Invoke-Test "$previewChannel cannot silently select stable or an unsupported preview channel" {
            $http.Responses["Registry:$previewChannel"] = [pscustomobject]@{ name = 'openclaw'; version = $version }
            Assert-Throws { & $workflowPath @workflow -ReleaseChannel $previewChannel } 'packageVersion'
            $otherChannel = 'alpha'
            $http.Responses["Registry:$previewChannel"].version = "2026.9.5-$otherChannel.1"
            Assert-Throws { & $workflowPath @workflow -ReleaseChannel $previewChannel } 'packageVersion'
            Assert-Throws { & $workflowPath @workflow -ReleaseChannel $previewChannel -GatewayVersion '2026.9.5-rc.1' } 'packageVersion'
            Assert-Throws { & $workflowPath @workflow -ReleaseChannel $previewChannel -SigningMode store } 'not Store'
            Assert-Equal (Test-Path $workflow.OutputPath) $false
        }
        Invoke-Test "$previewChannel ref override records channel identity independently of the stable pin" {
            $policy | Add-Member stableVersion '2026.9.3'
            Save-Policy
            $previewVersion = "2026.9.5-$previewChannel.2"
            Add-Release $previewVersion ('a' * 40) ('b' * 40)
            $http.Responses["Registry:$previewChannel"] = [pscustomobject]@{ name = 'openclaw'; version = $previewVersion }
            $http.Responses['GitHub:commits/preview-fix'] = [pscustomobject]@{ sha = $commit }
            Set-Package -Version $previewVersion
            $source = & $workflowPath @workflow -ReleaseChannel $previewChannel -SigningMode official -Ref 'preview-fix'
            Assert-Equal $source.resolvedCommit $commit
            Assert-Equal $source.releaseIdentitySource.resolvedCommit ('a' * 40)
            Assert-Equal $source.releaseIdentitySource.releaseTag "v$previewVersion"
            Assert-Equal @($http.Calls | Where-Object Key -eq 'Registry:2026.9.3').Count 0
            $http.Calls.Clear()
            $null = & $workflowPath @workflow -ReleaseChannel $previewChannel -SigningMode official -Ref 'preview-fix' -ReuseSnapshot
            Assert-Equal $http.Calls.Count 0
        }
    }
    Invoke-Test 'default policy selects npm latest and verifies the exact signed release' {
        Assert-Equal (Get-OpenClawPolicyRef $policy) 'stable'
        $source = Resolve-OpenClawSource $policy
        Assert-Equal $source.requestedRef 'stable'
        Assert-Equal $source.channel 'stable'
        Assert-Equal $source.packageVersion $version
        Assert-Equal $source.resolvedCommit $commit
        Assert-Equal $source.releaseTag "v$version"
        Assert-Equal $source.tagObject $tagObject
        Assert-Equal $source.registryIntegrity $integrity
        Assert-Equal @($source.PSObject.Properties).Count 9
        Assert-Equal @(Assert-OpenClawSource $source $policy -RequireChannel).Count 0
        $source.resolvedAt = [DateTime]::new(2026, 9, 4, 12, 0, 0, [DateTimeKind]::Utc)
        Assert-Equal @(Assert-OpenClawSource $source $policy -RequireChannel).Count 0
        $source.resolvedAt = [DateTime]::SpecifyKind($source.resolvedAt, [DateTimeKind]::Unspecified)
        Assert-Throws { Assert-OpenClawSource $source $policy -RequireChannel } 'resolvedAt'
        Assert-Equal ($http.Calls.Key -join '|') (
            "Registry:latest|Registry:$version|GitHub:git/ref/tags/v$version|" +
            "GitHub:git/tags/$tagObject|GitHub:contents/package.json?ref=$commit")
        foreach ($call in $http.Calls) {
            Assert-Equal $call.Timeout 30
            if ($PSVersionTable.PSVersion -ge [version]'7.4') { Assert-Equal $call.OperationTimeout 30 }
            Assert-Equal $call.Redirects 0
            Assert-Equal $call.Errors 'Stop'
            Assert-Equal $call.Headers.ContainsKey('Authorization') ($call.Key.StartsWith('GitHub:'))
        }
    }
    foreach ($verificationState in @('unsigned', 'absent', 'nonboolean', 'invalid-reason')) {
        Invoke-Test "stable source rejects $verificationState tag signing evidence" {
            $tag = $http.Responses["GitHub:git/tags/$tagObject"]
            if ($verificationState -eq 'unsigned') {
                $tag.verification = [pscustomobject]@{ verified = $false; reason = 'unsigned' }
            }
            elseif ($verificationState -eq 'absent') { $tag.PSObject.Properties.Remove('verification') }
            elseif ($verificationState -eq 'nonboolean') { $tag.verification.verified = 'true' }
            else { $tag.verification.reason = 'unknown_key' }
            foreach ($mode in @('unsigned', 'test', 'store', 'official')) {
                Assert-Throws { & $workflowPath @workflow -SigningMode $mode } 'valid GitHub-verified signature'
                Assert-Equal (Test-Path -LiteralPath $workflow.OutputPath) $false
                Assert-Equal $http.Calls[-1].Key "GitHub:git/tags/$tagObject"
            }
        }
    }
    Invoke-Test 'a new resolution follows an advancing stable channel' {
        $first = Resolve-OpenClawSource $policy
        Add-Release '2026.9.5' ('a' * 40) ('b' * 40)
        $http.Responses['Registry:latest'].version = '2026.9.5'
        $selected = Resolve-OpenClawSource $policy
        Assert-Equal $selected.resolvedCommit ('a' * 40)
        Assert-Equal $first.resolvedCommit $commit
        $identity = & (Join-Path $PSScriptRoot 'Get-MSIXReleaseIdentity.ps1') `
            -GatewayTag $selected.releaseTag -MSIXRevision 0
        Assert-Equal $identity.PackageVersion '2026.9.500.0'
        Assert-Equal $identity.ReleaseTag 'v2026.9.5-msix.0'
    }
    foreach ($missing in @('Registry:latest', "Registry:$version", "GitHub:git/ref/tags/v$version")) {
        Invoke-Test "missing $missing is terminal, with no fallback" {
            Add-Release '2026.6.35' ('e' * 40) ('f' * 40)
            $http.Responses.Remove($missing)
            Assert-Throws { Resolve-OpenClawSource $policy } 'Missing offline response'
            Assert-Equal $http.Calls[-1].Key $missing
            Assert-Equal @(@($http.Calls.Key) -match '2026\.6\.35|extended-stable').Count 0
        }
    }
    foreach ($case in @(
            @{ Name = 'registry name'; Edit = { $http.Responses["Registry:$version"].name = 'other' }; Error = 'exact registry' },
            @{ Name = 'registry version'; Edit = { $http.Responses["Registry:$version"].version = '2026.9.5' }; Error = 'exact registry' },
            @{ Name = 'registry repository'; Edit = { $http.Responses["Registry:$version"].repository.url += '/other' }; Error = 'repository' },
            @{ Name = 'registry integrity'; Edit = { $http.Responses["Registry:$version"].dist.integrity = 'sha512-invalid' }; Error = 'registryIntegrity' },
            @{ Name = 'registry gitHead'; Edit = { $http.Responses["Registry:$version"].gitHead = 'a' * 40 }; Error = 'gitHead' },
            @{ Name = 'lightweight tag'; Edit = { $http.Responses["GitHub:git/ref/tags/v$version"].object.type = 'commit' }; Error = 'annotated tag' },
            @{ Name = 'wrong tag ref'; Edit = { $http.Responses["GitHub:git/ref/tags/v$version"].ref = 'refs/tags/other' }; Error = 'annotated tag' },
            @{ Name = 'wrong tag SHA'; Edit = { $http.Responses["GitHub:git/tags/$tagObject"].sha = 'a' * 40 }; Error = 'tag object and name' },
            @{ Name = 'wrong tag label'; Edit = { $http.Responses["GitHub:git/tags/$tagObject"].tag = 'v2026.9.5' }; Error = 'tag object and name' },
            @{ Name = 'nested tag target'; Edit = { $http.Responses["GitHub:git/tags/$tagObject"].object.type = 'tag' }; Error = 'directly to a commit' },
            @{ Name = 'source name'; Edit = { Set-Package -Name 'other' }; Error = 'source package name' },
            @{ Name = 'source correction mismatch'; Edit = {
                    Add-Release "$version-2"; $http.Responses['Registry:latest'].version = "$version-2"
                    Set-Package $version
                }; Error = 'source package version' }
        )) {
        Invoke-Test "rejects $($case.Name)" { & $case.Edit; Assert-Throws { Resolve-OpenClawSource $policy } $case.Error }
    }
    Invoke-Test 'selected stable versions map to supported MSIX identities; gitHead is optional' {
        foreach ($case in @(
                @{ Version = '2026.9.4'; Build = 400 },
                @{ Version = '2026.9.32'; Build = 3200 },
                @{ Version = '2026.9.4-2'; Build = 420 },
                @{ Version = '2026.9.4-9'; Build = 490 }
            )) {
            $stable = $case.Version
            Add-Release $stable
            $http.Responses["Registry:$stable"].PSObject.Properties.Remove('gitHead')
            $http.Responses['Registry:latest'].version = $stable
            foreach ($ref in @('', $commit)) {
                $selected = Resolve-OpenClawSource $policy -Ref $ref
                Assert-Equal $selected.packageVersion $stable
                foreach ($revision in @(0, 9)) {
                    $identity = & (Join-Path $PSScriptRoot 'Get-MSIXReleaseIdentity.ps1') `
                        -GatewayTag "v$($selected.packageVersion)" -MSIXRevision $revision
                    Assert-Equal $identity.PackageVersion "2026.9.$($case.Build + $revision).0"
                    Assert-Equal $identity.ReleaseTag "v$stable-msix.$revision"
                }
            }
        }
    }
    foreach ($unsupported in @('2026.9.4-1', '2026.9.4-10', '2026.9.4-64')) {
        Invoke-Test "rejects unsupported correction $unsupported during selection and replay" {
            $saved = & $workflowPath @workflow
            Remove-Item -LiteralPath $workflow.OutputPath
            Add-Release $unsupported
            $http.Responses['Registry:latest'].version = $unsupported
            $http.Calls.Clear()
            Assert-Throws { & $workflowPath @workflow } 'correction suffix must be between 2 and 9'
            Assert-Equal $http.Calls.Count 1
            Assert-Equal (Test-Path -LiteralPath $workflow.OutputPath) $false

            $http.Calls.Clear()
            Assert-Throws { & $workflowPath @workflow -Ref $commit } 'correction suffix must be between 2 and 9'
            Assert-Equal $http.Calls.Count 2
            Assert-Equal (Test-Path -LiteralPath $workflow.OutputPath) $false

            $saved.packageVersion = $unsupported
            $saved.releaseTag = "v$unsupported"
            [IO.File]::WriteAllText($workflow.OutputPath, ($saved | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
            $http.Calls.Clear()
            Assert-Throws { & $workflowPath @workflow -ReuseSnapshot } 'correction suffix must be between 2 and 9'
            Assert-Equal $http.Calls.Count 0
            Remove-Item -LiteralPath $workflow.OutputPath

            $policy | Add-Member stableVersion $unsupported
            Save-Policy
            Assert-Throws { & $workflowPath @workflow } 'correction suffix must be between 2 and 9'
            Assert-Equal $http.Calls.Count 0
            Assert-Equal (Test-Path -LiteralPath $workflow.OutputPath) $false
        }
    }
    foreach ($invalid in @('2026.9.33', '2026.6.35-2', '2026.9.4-beta.1', '2026.09.4', '2026.9.4-0', '2026.9.4-01', '2026.9.4+build')) {
        Invoke-Test "rejects $invalid from both latest and a full SHA override" {
            $http.Responses['Registry:latest'].version = $invalid
            Assert-Throws { Resolve-OpenClawSource $policy } 'packageVersion'
            Assert-Equal $http.Calls.Count 1
            Set-Package $invalid
            Assert-Throws { Resolve-OpenClawSource $policy -Ref $commit } 'packageVersion'
        }
    }
    Invoke-Test 'a reviewed older stable pin queries only its exact release and remains officially approved' {
        Add-Release '2026.9.5' ('a' * 40) ('b' * 40)
        $http.Responses['Registry:latest'].version = '2026.9.5'
        $policy | Add-Member stableVersion $version
        Save-Policy
        $source = & $workflowPath @workflow -SigningMode official
        Assert-Equal $source.requestedRef $version
        Assert-Equal $source.resolvedCommit $commit
        Assert-Equal $http.Calls[0].Key "Registry:$version"
        Assert-Equal @(@($http.Calls.Key) -match 'Registry:latest').Count 0
    }
    Invoke-Test 'a workflow payload override preserves the advancing release identity' {
        Add-Release '2026.9.5' ('a' * 40) ('b' * 40)
        Add-Release '2026.9.7' ('e' * 40) ('f' * 40)
        $http.Responses['Registry:latest'].version = '2026.9.8'
        $policy | Add-Member stableVersion '2026.9.7'
        Save-Policy
        $source = & $workflowPath @workflow -SigningMode official -GatewayVersion '2026.9.5' -Ref ('a' * 40)
        Assert-Equal $source.requestedRef '2026.9.5'
        Assert-Equal $source.packageVersion '2026.9.5'
        Assert-Equal $source.resolvedCommit ('a' * 40)
        Assert-Equal $source.channel 'stable'
        Assert-Equal $http.Calls[0].Key 'Registry:2026.9.5'
        Assert-Equal $source.releaseIdentitySource.requestedRef '2026.9.7'
        Assert-Equal $source.releaseIdentitySource.packageVersion '2026.9.7'
        Assert-Equal $source.releaseIdentitySource.resolvedCommit ('e' * 40)
        Assert-Equal $source.releaseIdentitySource.releaseTag 'v2026.9.7'
        Assert-Equal @(@($http.Calls.Key) -match 'Registry:latest').Count 0
        $http.Calls.Clear()
        $replayed = & $workflowPath @workflow -SigningMode official -GatewayVersion '2026.9.5' -Ref ('a' * 40) -ReuseSnapshot
        Assert-Equal $replayed.resolvedCommit $source.resolvedCommit
        Assert-Throws {
            & $workflowPath @workflow -SigningMode official -GatewayVersion $version -Ref ('a' * 40) -ReuseSnapshot
        } 'requestedRef'
        Assert-Throws {
            & $workflowPath @workflow -SigningMode official -GatewayVersion '2026.9.5' -Ref ('b' * 40) -ReuseSnapshot
        } 'does not match the captured GatewayVersion release'
        Assert-Equal $http.Calls.Count 0
    }
    Invoke-Test 'a workflow payload override must remain below its release identity' {
        Assert-Throws {
            & $workflowPath @workflow -SigningMode official -GatewayVersion $version
        } 'older than the current stable release identity'
        Assert-Equal (Test-Path -LiteralPath $workflow.OutputPath) $false
    }
    Invoke-Test 'automatic publication captures and replays the exact matching stable source' {
        $source = & $workflowPath @workflow -SigningMode official -Ref $commit -RequestStorePublication -PublishRelease:$true
        Assert-Equal $source.resolvedCommit $source.releaseIdentitySource.resolvedCommit
        $http.Calls.Clear()
        $replayed = & $workflowPath @workflow -SigningMode official -Ref $commit -RequestStorePublication -PublishRelease:$true -ReuseSnapshot
        Assert-Equal $replayed.resolvedCommit $commit
        Assert-Equal $http.Calls.Count 0
    }
    foreach ($mode in @('unsigned', 'test', 'store')) {
        Invoke-Test "automatic Store request rejects $mode signing before source resolution" {
            Assert-Throws {
                & $workflowPath @workflow -SigningMode $mode -RequestStorePublication -PublishRelease:$true
            } 'require official signing'
            Assert-Equal $http.Calls.Count 0
        }
    }
    Invoke-Test 'automatic Store request rejects disabled GitHub publication before source resolution' {
        Assert-Throws {
            & $workflowPath @workflow -SigningMode official -RequestStorePublication
        } 'require official signing'
        Assert-Equal $http.Calls.Count 0
    }
    Invoke-Test 'automatic publication rejects an advanced stable selector before capturing source' {
        Add-Release '2026.9.7' ('a' * 40) ('b' * 40)
        $http.Responses['Registry:latest'].version = '2026.9.7'
        Assert-Throws {
            & $workflowPath @workflow -SigningMode official -Ref $commit -RequestStorePublication -PublishRelease:$true
        } 'payload and release identity to match'
        Assert-Equal (Test-Path -LiteralPath $workflow.OutputPath) $false
    }
    Invoke-Test 'automatic publication cannot reuse a manual compatibility snapshot' {
        Add-Release '2026.9.7' ('a' * 40) ('b' * 40)
        $http.Responses['Registry:latest'].version = '2026.9.7'
        $null = & $workflowPath @workflow -SigningMode official -Ref $commit
        Assert-Throws {
            & $workflowPath @workflow -SigningMode official -Ref $commit -RequestStorePublication -PublishRelease:$true -ReuseSnapshot
        } 'payload and release identity to match'
    }
    Invoke-Test 'workflow version overrides reject invalid or ambiguous selectors before HTTP' {
        Assert-Throws { & $workflowPath @workflow -GatewayVersion 'latest' } 'GatewayVersion|packageVersion'
        Assert-Throws { & $workflowPath @workflow -GatewayVersion $version -Ref $commit } 'cannot both select'
        Assert-Equal $http.Calls.Count 0
    }
    Invoke-Test 'a withdrawn or mismatched exact pin never falls back' {
        $policy | Add-Member stableVersion '2026.8.31'
        Assert-Throws { Resolve-OpenClawSource $policy } 'Missing offline response'
        Assert-Equal $http.Calls.Count 1
        $http.Responses['Registry:2026.8.31'] = $http.Responses["Registry:$version"]
        Assert-Throws { Resolve-OpenClawSource $policy } 'stableVersion pin'
        Assert-Equal $http.Calls.Count 2
    }
    Invoke-Test 'SHA, tag, and branch overrides stay unsigned provenance and ignore the channel pin' {
        $policy | Add-Member stableVersion '2026.8.31'
        foreach ($ref in @($commit, "v$version", 'feature/source')) {
            $http.Responses["GitHub:commits/$([Uri]::EscapeDataString($ref))"] = [pscustomobject]@{ sha = $commit }
            $source = Resolve-OpenClawSource $policy -Ref $ref
            Assert-Equal $source.requestedRef $ref
            Assert-Equal $source.channel ''
            Assert-Equal $source.packageVersion $version
            Assert-Throws { Assert-OpenClawSource $source $policy -RequireChannel } 'channel-resolved'
        }
        Assert-Equal @(@($http.Calls.Key) -match '^Registry:').Count 0
        $http.Responses["GitHub:commits/$commit"].sha = 'a' * 40
        Assert-Throws { Resolve-OpenClawSource $policy -Ref $commit } 'full SHA override'
    }
    Invoke-Test 'extended-stable selectors and invalid source policies fail before HTTP' {
        foreach ($ref in @('extended-stable', 'refs/heads/extended-stable', 'refs/tags/extended-stable/test')) {
            Assert-Throws { Resolve-OpenClawSource $policy -Ref $ref } 'extended-stable'
        }
        $policy.channel = 'extended-stable'
        Assert-Throws { Resolve-OpenClawSource $policy } 'channel'
        $policy.channel = 'stable'
        $policy | Add-Member stableVersion '2026.6.35'
        Assert-Throws { Resolve-OpenClawSource $policy } 'packageVersion'
        $policy.PSObject.Properties.Remove('stableVersion')
        $policy.repository += '/other'
        Assert-Throws { Resolve-OpenClawSource $policy } 'repository'
        Assert-Equal $http.Calls.Count 0
    }
    Invoke-Test 'snapshots are write-once UTF8 LF; replay preserves bytes without network' {
        $source = & $workflowPath @workflow
        $bytes = [IO.File]::ReadAllBytes($workflow.OutputPath)
        Assert-Equal $bytes[0] ([byte][char]'{')
        Assert-Equal ($bytes -contains 13) $false
        $http.Calls.Clear()
        $replayed = & $workflowPath @workflow -ReuseSnapshot
        Assert-Equal $replayed.resolvedCommit $source.resolvedCommit
        Assert-Equal ([Convert]::ToBase64String([IO.File]::ReadAllBytes($workflow.OutputPath))) ([Convert]::ToBase64String($bytes))
        Assert-Throws { & $workflowPath @workflow } 'already exists'
        foreach ($field in @('WorkflowRunId', 'PackagingCommit', 'SigningMode', 'Ref', 'GatewayVersion')) {
            $changed = $workflow.Clone()
            $changed[$field] = @{
                WorkflowRunId = '999'; PackagingCommit = 'e' * 40; SigningMode = 'test'
                Ref = "v$version"; GatewayVersion = '2026.9.3'
            }[$field]
            Assert-Throws {
                & $workflowPath @changed -ReuseSnapshot
            } 'workflow identity|requested selector|source channel|release identity source'
        }
        Assert-Equal $http.Calls.Count 0
    }
    Invoke-Test 'missing snapshots require a new run' {
        Assert-Throws { & $workflowPath @workflow -ReuseSnapshot } 'Start a new workflow run'
        Assert-Equal $http.Calls.Count 0
    }
    foreach ($case in @(
            @{ Ref = 'refs/heads/main'; Event = 'push'; Override = ''; Route = 'trusted' },
            @{ Ref = 'refs/heads/main'; Event = 'workflow_dispatch'; Override = ''; Route = 'trusted' },
            @{ Ref = 'refs/heads/main'; Event = 'workflow_dispatch'; Override = $commit; Route = 'read-only' },
            @{ Ref = 'refs/heads/topic'; Event = 'workflow_dispatch'; Override = ''; Route = 'read-only' },
            @{ Ref = 'refs/heads/topic'; Event = 'workflow_dispatch'; Override = $commit; Route = 'read-only' },
            @{ Ref = 'refs/tags/build-proof'; Event = 'workflow_dispatch'; Override = ''; Route = 'read-only' },
            @{ Ref = 'refs/tags/build-proof'; Event = 'workflow_dispatch'; Override = $commit; Route = 'read-only' },
            @{ Ref = 'refs/pull/42/merge'; Event = 'pull_request'; Override = ''; Route = 'read-only' }
        )) {
        Invoke-Test "routes $($case.Event) $($case.Ref) selector '$($case.Override)' without trust promotion" {
            $workflow.GitHubRef = $case.Ref
            $workflow.WorkflowRef = "openclaw/openclaw-windows-packaging/.github/workflows/gateway-msix.yml@$($case.Ref)"
            $workflow.EventName = $case.Event
            $source = & $workflowPath @workflow -Ref $case.Override
            Assert-Equal $source.buildRoute $case.Route
            Add-Release '2026.9.8' ('e' * 40) ('f' * 40)
            $http.Responses['Registry:latest'].version = '2026.9.8'
            $http.Calls.Clear()
            $source.buildRoute = 'trusted'
            [IO.File]::WriteAllText($workflow.OutputPath, ($source | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
            $replayed = & $workflowPath @workflow -Ref $case.Override -ReuseSnapshot
            Assert-Equal $replayed.buildRoute $case.Route
            Assert-Equal $replayed.resolvedCommit $commit
            Assert-Equal $http.Calls.Count 0
        }
    }
    Invoke-Test 'foreign workflow and unsupported event/ref combinations fail before HTTP' {
        foreach ($change in @(
                @{ WorkflowRef = 'foreign/repository/.github/workflows/gateway-msix.yml@refs/heads/main' },
                @{ WorkflowRef = 'openclaw/openclaw-windows-packaging/.github/workflows/other.yml@refs/heads/main' },
                @{ GitHubRef = 'refs/heads/topic' },
                @{ EventName = 'pull_request' },
                @{ EventName = 'workflow_run' }
            )) {
            $changed = $workflow.Clone()
            foreach ($key in $change.Keys) { $changed[$key] = $change[$key] }
            Assert-Throws { & $workflowPath @changed } 'workflow ref|context'
        }
        Assert-Equal $http.Calls.Count 0
    }
    Invoke-Test 'snapshot workflow context cannot be changed or omitted during replay' {
        $source = & $workflowPath @workflow
        $http.Calls.Clear()
        foreach ($field in @('workflowRef', 'githubRef', 'eventName')) {
            $changed = $source | ConvertTo-Json | ConvertFrom-Json
            $changed.$field = 'foreign'
            [IO.File]::WriteAllText($workflow.OutputPath, ($changed | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
            Assert-Throws { & $workflowPath @workflow -ReuseSnapshot } 'workflow identity'
            $changed.PSObject.Properties.Remove($field)
            [IO.File]::WriteAllText($workflow.OutputPath, ($changed | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
            Assert-Throws { & $workflowPath @workflow -ReuseSnapshot } 'Missing required field'
        }
        Assert-Equal $http.Calls.Count 0
    }
    Invoke-Test 'non-main releases and non-dispatch signing fail before source capture' {
        foreach ($mode in @('official', 'store')) {
            $changed = $workflow.Clone()
            $changed.GitHubRef = 'refs/heads/topic'
            $changed.WorkflowRef = 'openclaw/openclaw-windows-packaging/.github/workflows/gateway-msix.yml@refs/heads/topic'
            Assert-Throws { & $workflowPath @changed -SigningMode $mode } 'main workflow ref'
        }
        $changed = $workflow.Clone()
        $changed.EventName = 'push'
        Assert-Throws { & $workflowPath @changed -SigningMode test } 'workflow dispatch'
        Assert-Equal $http.Calls.Count 0
    }
    Invoke-Test 'changed or withdrawn policy pins cannot replay a saved selector' {
        $policy | Add-Member stableVersion $version
        Save-Policy
        $null = & $workflowPath @workflow
        $http.Calls.Clear()
        $policy.stableVersion = '2026.9.5'
        Save-Policy
        Assert-Throws { & $workflowPath @workflow -ReuseSnapshot } 'requestedRef'
        $policy.PSObject.Properties.Remove('stableVersion')
        Save-Policy
        Assert-Throws { & $workflowPath @workflow -ReuseSnapshot } 'requestedRef'
        Assert-Equal $http.Calls.Count 0
    }
    Invoke-Test 'structurally invalid saved source fields are rejected offline' {
        $source = Resolve-OpenClawSource $policy
        $http.Calls.Clear()
        foreach ($field in @('resolvedCommit', 'packageVersion', 'releaseTag', 'tagObject', 'resolvedAt', 'registryIntegrity')) {
            $changed = $source | ConvertTo-Json | ConvertFrom-Json
            $changed.$field = 'invalid'
            Assert-Throws { Assert-OpenClawSource $changed $policy } $field
        }
        $source.packageVersion = @($version)
        Assert-Throws { Assert-OpenClawSource $source $policy } 'packageVersion'
        $source.packageVersion = $version
        $source.PSObject.Properties.Remove('repository')
        Assert-Throws { Assert-OpenClawSource $source $policy } 'repository'
        Assert-Equal $http.Calls.Count 0
    }
    foreach ($mode in @('test', 'official', 'store')) {
        Invoke-Test "$mode release follows stable and replays the captured release after latest advances" {
            Add-Release '2026.9.7' ('a' * 40) ('b' * 40)
            $http.Responses['Registry:latest'].version = '2026.9.7'
            $source = & $workflowPath @workflow -SigningMode $mode
            Assert-Equal $source.resolvedCommit ('a' * 40)
            Assert-Equal $source.releaseTag 'v2026.9.7'
            Assert-Equal $source.packageVersion '2026.9.7'
            Add-Release '2026.9.8' ('e' * 40) ('f' * 40)
            $http.Responses['Registry:latest'].version = '2026.9.8'
            $http.Calls.Clear()
            $replayed = & $workflowPath @workflow -SigningMode $mode -ReuseSnapshot
            Assert-Equal $replayed.resolvedCommit $source.resolvedCommit
            Assert-Equal $replayed.releaseTag $source.releaseTag
            Assert-Equal $http.Calls.Count 0
        }
        Invoke-Test "$mode release builds a full SHA override and captures stable release identity" {
            $source = & $workflowPath @workflow -SigningMode $mode -Ref $commit
            Assert-Equal $source.resolvedCommit $commit
            Assert-Equal $source.buildRoute 'read-only'
            Assert-Equal $source.channel ''
            Assert-Equal $source.requestedRef $commit
            Assert-Equal $source.releaseIdentitySource.channel 'stable'
            Assert-Equal $source.releaseIdentitySource.requestedRef 'stable'
            Assert-Equal $source.releaseIdentitySource.resolvedCommit $commit
            $http.Calls.Clear()
            $replayed = & $workflowPath @workflow -SigningMode $mode -Ref $commit -ReuseSnapshot
            Assert-Equal $replayed.resolvedCommit $commit
            Assert-Throws { & $workflowPath @workflow -SigningMode $mode -Ref ('a' * 40) -ReuseSnapshot } 'requested selector'
            Assert-Equal $http.Calls.Count 0
        }
        Invoke-Test "$mode release builds a branch override at a different commit" {
            $hotfixCommit = 'a' * 40
            $http.Responses['GitHub:commits/hotfix%2Fgateway'] = [pscustomobject]@{ sha = $hotfixCommit }
            Set-Package -Commit $hotfixCommit
            $source = & $workflowPath @workflow -SigningMode $mode -Ref 'hotfix/gateway'
            Assert-Equal $source.requestedRef 'hotfix/gateway'
            Assert-Equal $source.resolvedCommit $hotfixCommit
            Assert-Equal $source.packageVersion $version
            Assert-Equal $source.releaseIdentitySource.resolvedCommit $commit
            Assert-Equal $source.releaseIdentitySource.releaseTag "v$version"
        }
        Invoke-Test "$mode release rejects a ref whose payload version is newer than stable identity" {
            $hotfixCommit = 'a' * 40
            $http.Responses['GitHub:commits/next'] = [pscustomobject]@{ sha = $hotfixCommit }
            Set-Package -Version '2026.9.5' -Commit $hotfixCommit
            Assert-Throws {
                & $workflowPath @workflow -SigningMode $mode -Ref 'next'
            } 'not newer than the current stable release identity'
            Assert-Equal (Test-Path -LiteralPath $workflow.OutputPath) $false
        }
        Invoke-Test "$mode release rejects ambiguous ref and version selectors before HTTP" {
            Assert-Throws {
                & $workflowPath @workflow -SigningMode $mode -Ref 'hotfix/gateway' -GatewayVersion $version
            } 'full SHA Ref assertion'
            Assert-Equal $http.Calls.Count 0
        }
        Invoke-Test "$mode release rejects a mismatched GatewayVersion SHA assertion" {
            Add-Release '2026.9.3' ('a' * 40) ('b' * 40)
            Assert-Throws {
                & $workflowPath @workflow -SigningMode $mode -GatewayVersion '2026.9.3' -Ref $commit
            } 'does not match the captured GatewayVersion release'
            Assert-Equal (Test-Path -LiteralPath $workflow.OutputPath) $false
        }
        Invoke-Test "$mode release cannot replay a ref override without its stable identity" {
            $source = & $workflowPath @workflow -Ref $commit
            $source.signingMode = $mode
            [IO.File]::WriteAllText($workflow.OutputPath, ($source | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
            $http.Calls.Clear()
            Assert-Throws { & $workflowPath @workflow -SigningMode $mode -Ref $commit -ReuseSnapshot } 'release identity source'
            Assert-Equal $http.Calls.Count 0
        }
    }
    Write-Host "Passed $testCount OpenClaw source tests."
}
finally {
    $env:GH_TOKEN = $originalToken
    Remove-Item -LiteralPath $testRoot -Recurse -Force
}
