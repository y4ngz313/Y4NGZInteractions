<#
.SYNOPSIS
    Re-package Y4NGZInteractions and upload it to Thunderstore.
.DESCRIPTION
    One command for the whole upload path of the package. Each step refuses with exit 1
    before anything is staged:

      1. The working tree is clean. Paths under .claude/skills/ and
         .claude/approvals.local.json are ignored.
      2. `git fetch origin`, then HEAD is an ancestor of origin/main.
      3. Package name matches Y4NGZInteractions, Directory.Build.props defines a valid
         three-part Y4NGZInteractionsVersion, CHANGELOG.md carries a matching section with
         no Unreleased heading, public-tree and markdown-link checks pass, and the shared
         thunderstore-upload.ps1 script is available.

    Then it stages and verifies the archive through release/stage-y4ngz-interactions.ps1
    into release/dist and calls thunderstore-upload.ps1 on the zip. With -DryRun the
    uploader runs all checks without sending a write request. A real upload needs a valid
    publish grant in .claude/approvals.local.json and the Thunderstore token file.
.PARAMETER Package
    The Thunderstore package name: Y4NGZInteractions. Any other name is refused.
.PARAMETER DryRun
    Passed to the uploader: every check runs and no write request is sent.
.PARAMETER ApiBaseUri
    Passed to the uploader when given.
.PARAMETER TokenPath
    Passed to the uploader when given.
.PARAMETER PollTimeoutSec
    Passed to the uploader when given.
.PARAMETER PollIntervalSec
    Passed to the uploader when given.
.PARAMETER UploaderPath
    Explicit path to thunderstore-upload.ps1. When omitted, checks
    .agents/scripts/thunderstore-upload.ps1 under this repository, then two directories up
    in the workspace library, then $env:Y4NGZ_THUNDERSTORE_UPLOAD_SCRIPT.
.NOTES
    Exit codes: 0 uploaded and seen live (or a dry run that passed), 1 refused or staging
    failed before any upload, 2 live data or origin unavailable, or the upload failed.
.EXAMPLE
    powershell -NoProfile -File release/publish-thunderstore.ps1 -Package Y4NGZInteractions -DryRun
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Package,
    [switch]$DryRun,
    [string]$ApiBaseUri,
    [string]$TokenPath,
    [int]$PollTimeoutSec,
    [int]$PollIntervalSec,
    [string]$UploaderPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$expectedPackage = 'Y4NGZInteractions'

function Stop-Chain([int]$Code, [string]$Message) {
    Write-Host $Message
    exit $Code
}

function Invoke-Git([string[]]$Arguments) {
    # Windows PowerShell 5.1 turns redirected native stderr into error records that
    # terminate under Stop; run git under Continue and judge $script:GitExit.
    $ErrorActionPreference = 'Continue'
    $output = @(& git -C $repoRoot -c core.quotepath=off @Arguments 2>&1)
    $script:GitExit = $LASTEXITCODE
    return @($output | Where-Object { $_ -isnot [Management.Automation.ErrorRecord] } | ForEach-Object { "$_" })
}

function Invoke-Child([string]$Script, [string[]]$Arguments) {
    # Runs a script in its own PowerShell, echoes its output and returns its exit code;
    # the lines stay in $script:ChildOutput.
    $ErrorActionPreference = 'Continue'
    $script:ChildOutput = @(& powershell -NoProfile -ExecutionPolicy Bypass -File $Script @Arguments 2>&1 | ForEach-Object { "$_" })
    $code = $LASTEXITCODE
    foreach ($line in $script:ChildOutput) { Write-Host $line }
    return $code
}

function Resolve-UploaderScript([string]$ExplicitPath) {
    $candidates = @()
    if (-not [string]::IsNullOrWhiteSpace($ExplicitPath)) {
        $candidates += $ExplicitPath
    } else {
        $candidates += (Join-Path $repoRoot '.agents/scripts/thunderstore-upload.ps1')
        $parent = Split-Path -Parent $repoRoot
        if ($parent) {
            $grandParent = Split-Path -Parent $parent
            if ($grandParent) {
                $candidates += (Join-Path $grandParent '.agents/scripts/thunderstore-upload.ps1')
            }
        }
        if (-not [string]::IsNullOrWhiteSpace($env:Y4NGZ_THUNDERSTORE_UPLOAD_SCRIPT)) {
            $candidates += $env:Y4NGZ_THUNDERSTORE_UPLOAD_SCRIPT
        }
    }
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            return (Resolve-Path -LiteralPath $candidate).ProviderPath
        }
    }
    return $null
}

# 1. Clean tree.
$status = Invoke-Git @('status', '--porcelain', '--untracked-files=all')
if ($script:GitExit -ne 0) { Stop-Chain 1 'REFUSED: git status failed.' }
$dirty = @($status | Where-Object {
        $line = $_
        @(
            $line.Substring(3) -split ' -> ' |
                ForEach-Object { $_.Trim('"') } |
                Where-Object { -not $_.StartsWith('.claude/skills/') -and $_ -ne '.claude/approvals.local.json' }
        ).Count -gt 0
    })
if ($dirty.Count -gt 0) {
    Stop-Chain 1 ("REFUSED: the working tree is not clean ($($dirty.Count) path(s)):`n" + (($dirty | Select-Object -First 20 | ForEach-Object { "  $_" }) -join "`n"))
}

# 2. HEAD is on origin/main.
Invoke-Git @('fetch', '--quiet', 'origin') | Out-Null
if ($script:GitExit -ne 0) { Stop-Chain 2 'UNAVAILABLE: git fetch origin failed; cannot prove HEAD is on origin/main.' }
Invoke-Git @('merge-base', '--is-ancestor', 'HEAD', 'origin/main') | Out-Null
if ($script:GitExit -ne 0) { Stop-Chain 1 'REFUSED: HEAD is not an ancestor of origin/main; merge the release PR and upload from the merged commit.' }
$head = @(Invoke-Git @('rev-parse', 'HEAD'))[0].Trim()

# 3. Release state and repo checks.
if ($Package -cne $expectedPackage) {
    Stop-Chain 1 "REFUSED: '$Package' is not a package of this repository (known: $expectedPackage)."
}

$propsPath = Join-Path $repoRoot 'Directory.Build.props'
if (-not (Test-Path -LiteralPath $propsPath -PathType Leaf)) {
    Stop-Chain 1 "REFUSED: Directory.Build.props not found at $propsPath."
}
[xml]$props = Get-Content -LiteralPath $propsPath -Raw
$version = [string]$props.Project.PropertyGroup.Y4NGZInteractionsVersion
if ([string]::IsNullOrWhiteSpace($version) -or $version -notmatch '^\d+\.\d+\.\d+$') {
    Stop-Chain 1 "REFUSED: Directory.Build.props Y4NGZInteractionsVersion '$version' is missing or not a three-part version."
}

$changelogPath = Join-Path $repoRoot 'CHANGELOG.md'
if (-not (Test-Path -LiteralPath $changelogPath -PathType Leaf)) {
    Stop-Chain 1 "REFUSED: CHANGELOG.md not found at $changelogPath."
}
$changelogText = Get-Content -LiteralPath $changelogPath -Raw
if ($changelogText -match '(?m)^##\s+Unreleased\b') {
    Stop-Chain 1 'REFUSED: CHANGELOG.md contains an Unreleased heading.'
}
if ($changelogText -notmatch ("(?m)^##\s+" + [regex]::Escape($version) + "\b")) {
    Stop-Chain 1 "REFUSED: CHANGELOG.md has no '## $version' section."
}

$publicTreeCode = Invoke-Child (Join-Path $repoRoot 'scripts/test-public-tree.ps1') @()
if ($publicTreeCode -ne 0) { Stop-Chain 1 "REFUSED: scripts/test-public-tree.ps1 exited $publicTreeCode." }
$linksCode = Invoke-Child (Join-Path $repoRoot 'scripts/test-markdown-links.ps1') @()
if ($linksCode -ne 0) { Stop-Chain 1 "REFUSED: scripts/test-markdown-links.ps1 exited $linksCode." }

$resolvedUploader = Resolve-UploaderScript -ExplicitPath $UploaderPath
if (-not $resolvedUploader) {
    Stop-Chain 1 'REFUSED: thunderstore-upload.ps1 not found; pass -UploaderPath or run from a workspace with .agents/scripts/thunderstore-upload.ps1.'
}
Write-Host "chain: $Package $version at $head"

# 4. Stage.
$zipPath = Join-Path $repoRoot "release/dist/y4ngz313-$Package-$version.zip"
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
$stageCode = Invoke-Child (Join-Path $repoRoot 'release/stage-y4ngz-interactions.ps1') @()
if ($stageCode -ne 0) { Stop-Chain 1 "REFUSED: release/stage-y4ngz-interactions.ps1 exited $stageCode; nothing was uploaded." }
if (-not (Test-Path -LiteralPath $zipPath -PathType Leaf)) { Stop-Chain 1 "REFUSED: staging produced no $zipPath; nothing was uploaded." }

# 5. Upload.
$uploadArguments = @('-ZipPath', $zipPath, '-Name', $Package, '-Version', $version, '-Commit', $head, '-RepoRoot', $repoRoot)
if ($DryRun) { $uploadArguments += '-DryRun' }
foreach ($name in 'ApiBaseUri', 'TokenPath', 'PollTimeoutSec', 'PollIntervalSec') {
    if ($PSBoundParameters.ContainsKey($name)) { $uploadArguments += @("-$name", [string]$PSBoundParameters[$name]) }
}
$uploadCode = Invoke-Child $resolvedUploader $uploadArguments
if ($uploadCode -ne 0) { exit $uploadCode }

# 6. Mirror.
Write-Host "chain: no separate public mirror for $Package."
exit 0
