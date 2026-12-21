# package-tester-win.ps1 — build + pack + upload a Windows tester release (Velopack).
#
# DEPRECATED: releases are now cut by the CI workflow .github/workflows/release.yml (push a
# v* tag -> Windows + Linux packages published to THIS repo's Releases). This script targets the
# RETIRED w0rldx/XE-Local-AI-Engine.Tester-App repository and is kept for reference only.
#
# The versioned form of the manual tester-build flow: builds the SPA, publishes the
# single-file self-contained win-x64 host (tester update flavor), generates release
# notes with a pinned git-cliff, packs with vpk 1.2.161 and uploads to the tester repo.
#
# Prerequisites:
#   - $env:VPK_TOKEN  GitHub PAT with release access to the tester repo (never commit it)
#   - pnpm, dotnet SDK (per global.json), dnx, gh CLI (authenticated) on PATH
#
# Usage (from the repo root):
#   $env:VPK_TOKEN = "<token>"
#   $env:XE_TESTER_GITHUB_APP_CLIENT_ID = "<GitHub App client ID>"
#   .\publish\package-tester-win.ps1                     # version read from eng/ReleaseVersion.props
#   .\publish\package-tester-win.ps1 -SkipUpload         # pack only, no GitHub upload
#   .\publish\package-tester-win.ps1 -PublishDraft -ExpectedPortableSha256 <sha256>
#
# Gotchas encoded here (learned the hard way):
#   - .env is gitignored: a fresh checkout builds the SPA without VITE_ values. The env
#     schema check runs at APP STARTUP in the browser (not during `vite build`), so a
#     missing value surfaces only as a blank page. Seed .env from .env.template.
#   - vpk 1.2.161 `pack` has NO --pre flag; prerelease state rides the SemVer suffix.
#     --pre IS valid on `vpk upload github`.
#   - If HEAD is already tagged, git-cliff --unreleased is EMPTY (commits-after-latest-tag)
#     and you ship notes with only a date. Mirror scripts/generate-release-notes.sh:
#     --latest when HEAD is tagged, else --unreleased --tag.
#   - vpk sets the GH release body only when it CREATES the release; a re-upload to an
#     existing release leaves the body stale. `gh release edit` forces the notes.
#   - `vpk upload --merge` REWRITES releases.win.json and RELEASES on its way out, so neither can
#     ever byte-match the pack-time manifest. Only the three content packages are hash-compared;
#     the indexes are checked semantically (Assert-VelopackChannelIndex). Verified the
#     hard way on 0.1.0-rc.5.0, where a sound draft was blocked by exactly that mismatch.
#   - `dotnet test` exits 0 when ZERO test projects enrol (a misnamed project, or a lost
#     IsTestingPlatformApplication / TestingPlatformDotnetTestSupport property). The only signal is
#     the absence of an MTP "Passed!"/"Failed!" summary, so the test output is grepped for it.
#     Without that check a silent green ships as a validated release.
#   - $env:TZ does NOT reproduce CI's TZ=Europe/Berlin here. TZ is a Unix-only mechanism in .NET
#     (TimeZoneInfo.Unix.NonAndroid.cs reads it; TimeZoneInfo.Windows.cs resolves the local zone from
#     kernel32!GetDynamicTimeZoneInformation and reads no environment variable at all). The machine's
#     zone is asserted instead — see -AllowUtcTestTimeZone.

#Requires -Version 7.0
# PowerShell 7+, not Windows PowerShell 5.1: this script sets $ErrorActionPreference = "Stop" AND redirects
# native-command stderr (`gh ... 2>&1`) to inspect a 404. Under 5.1 that combination turns the redirected
# stderr into a terminating error, which would break the "release not found" path in Get-GitHubReleaseByTag.
# (The sibling publish/windows/uninstall-xe-local-ai-engine.ps1 requires only 5.1 — it does neither.)

[CmdletBinding()]
param(
    # Optional assertion, WITHOUT the leading 'v'. When supplied it must match
    # VersionPrefix-VersionSuffix from eng/ReleaseVersion.props exactly.
    [string]$Version,
    [string]$GitHubAppClientId = $env:XE_TESTER_GITHUB_APP_CLIENT_ID,
    [string]$TesterRepo = "https://github.com/w0rldx/XE-Local-AI-Engine.Tester-App",
    [switch]$SkipUpload,
    [switch]$PublishDraft,
    [string]$ExpectedPortableSha256,
    # Escape hatch for a genuinely UTC packaging machine: accepts the reduced time-zone coverage
    # instead of failing. Prefer changing the machine zone over passing this.
    [switch]$AllowUtcTestTimeZone
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $repoRoot

function Assert-LastExitCode {
    param([Parameter(Mandatory)][string]$Operation)

    if ($LASTEXITCODE -ne 0) {
        throw "$Operation failed (exit code $LASTEXITCODE)."
    }
}

function Get-ProjectVersion {
    $versionPropsPath = Join-Path "eng" "ReleaseVersion.props"
    [xml]$props = Get-Content $versionPropsPath
    $prefix = ($props.Project.PropertyGroup.VersionPrefix | Where-Object { $_ }) | Select-Object -First 1
    $suffix = ($props.Project.PropertyGroup.VersionSuffix | Where-Object { $_ }) | Select-Object -First 1
    if (-not $prefix) {
        throw "Could not read VersionPrefix from eng/ReleaseVersion.props."
    }

    if ($suffix) { return "$prefix-$suffix" }
    return [string]$prefix
}

function Get-GitHubReleaseByTag {
    param(
        [Parameter(Mandatory)][string]$ReleaseTag,
        [Parameter(Mandatory)][string]$RepositorySlug
    )

    $releaseOutput = @(gh release view $ReleaseTag --repo $RepositorySlug --json isDraft,tagName,name,assets 2>&1)
    if ($LASTEXITCODE -eq 0) {
        return ($releaseOutput -join "`n") | ConvertFrom-Json
    }

    $errorText = $releaseOutput -join "`n"
    if ($errorText -match '(?i)(release not found|HTTP 404)') {
        return $null
    }

    throw "GitHub release lookup failed for '$ReleaseTag':`n$errorText"
}

# Resolve the tester release for a version REGARDLESS of how its tag was spelled. Historical tester releases
# carry a BARE tag ("0.1.0-rc.4.1") and only their release NAME has the 'v' — `gh release view v0.1.0-rc.4.1`
# answers "release not found" for the currently-live release. This script uploads with `--tag v<version>`, so
# newly created releases are v-prefixed while every pre-existing one is bare; both forms must be handled
# indefinitely. A lookup that probes only one form makes the already-published guard blind to the live
# release and lets `vpk upload --merge` push untested assets into a shipped update feed.
function Find-GitHubRelease {
    param(
        [Parameter(Mandatory)][string]$ReleaseVersion,
        [Parameter(Mandatory)][string]$RepositorySlug
    )

    $candidateTags = @("v$ReleaseVersion", $ReleaseVersion)
    foreach ($candidateTag in $candidateTags) {
        $release = Get-GitHubReleaseByTag -ReleaseTag $candidateTag -RepositorySlug $RepositorySlug
        if ($null -ne $release) { return $release }
    }

    # Fallback: a release whose NAME identifies the version but whose tag is spelled some third way.
    $listOutput = @(gh release list --repo $RepositorySlug --limit 200 --json name,tagName 2>&1)
    if ($LASTEXITCODE -ne 0) {
        throw "GitHub release list failed for '$RepositorySlug':`n$($listOutput -join "`n")"
    }
    $matchingRelease = @(($listOutput -join "`n") | ConvertFrom-Json | Where-Object {
        $candidateTags -contains $_.name -or $candidateTags -contains $_.tagName
    }) | Select-Object -First 1
    if ($null -ne $matchingRelease) {
        # Re-fetch by the real tag: `gh release list --json` cannot return the assets array.
        return Get-GitHubReleaseByTag -ReleaseTag $matchingRelease.tagName -RepositorySlug $RepositorySlug
    }

    return $null
}

function Get-RemoteTagCommit {
    param(
        [Parameter(Mandatory)][string]$Tag,
        [Parameter(Mandatory)][string]$RepositoryUrl
    )

    $tagRefs = @(git ls-remote --exit-code --tags $RepositoryUrl "refs/tags/$Tag" "refs/tags/$Tag^{}" 2>&1)
    if ($LASTEXITCODE -eq 2) {
        return $null
    }
    if ($LASTEXITCODE -ne 0) {
        throw "Could not resolve tag '$Tag' in the canonical source repository '$RepositoryUrl':`n$($tagRefs -join "`n")"
    }

    $parsedRefs = @(
        foreach ($line in $tagRefs) {
            if ($line -match '^([0-9a-fA-F]{40,64})\s+(.+)$') {
                [pscustomobject]@{ Commit = $Matches[1]; Ref = $Matches[2] }
            }
        }
    )
    $peeledTag = $parsedRefs | Where-Object Ref -EQ "refs/tags/$Tag^{}" | Select-Object -First 1
    $directTag = $parsedRefs | Where-Object Ref -EQ "refs/tags/$Tag" | Select-Object -First 1
    $resolvedTag = if ($null -ne $peeledTag) { $peeledTag } else { $directTag }
    if ($null -eq $resolvedTag) {
        throw "Canonical source tag lookup for '$Tag' returned no parseable tag ref."
    }

    return $resolvedTag.Commit
}

function Assert-RemoteSourceTagAtHead {
    param(
        [Parameter(Mandatory)][string]$Tag,
        [Parameter(Mandatory)][string]$HeadCommit,
        [Parameter(Mandatory)][string]$RepositoryUrl
    )

    $remoteTagCommit = Get-RemoteTagCommit -Tag $Tag -RepositoryUrl $RepositoryUrl
    if ([string]::IsNullOrWhiteSpace($remoteTagCommit)) {
        throw "Tag '$Tag' does not exist in the canonical source repository '$RepositoryUrl'. Push the source tag before publishing the tester draft."
    }
    if ($remoteTagCommit -ne $HeadCommit) {
        throw "Canonical source tag '$Tag' resolves to $remoteTagCommit, not HEAD $HeadCommit. Refusing to publish a draft whose source tag does not identify this commit."
    }
}

function Get-ViteReleaseEnvironmentConflict {
    param([Parameter(Mandatory)][string]$FrontendDirectory)

    $conflicts = [System.Collections.Generic.List[string]]::new()
    foreach ($fileName in @('.env', '.env.local', '.env.production', '.env.production.local')) {
        if (Test-Path (Join-Path $FrontendDirectory $fileName) -PathType Leaf) {
            $conflicts.Add($fileName)
        }
    }
    foreach ($variable in @(Get-ChildItem Env: | Where-Object Name -Like 'VITE_*')) {
        $conflicts.Add("environment variable $($variable.Name)")
    }

    return @($conflicts)
}

function Get-ExpectedVelopackAsset {
    param([Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Assets)

    # vpk 1.2.0 writes a build-local upload manifest into --outputDir that it never uploads. Verified on
    # Windows 11 2026-08-02: the rc.4.1 pack output still carries Releases\assets.win.json alongside its five
    # artifacts (same mtime, same vpk pin — 1.2.0 has been pinned since 5da4b16a, 2026-07-06), while the
    # published 0.1.0-rc.4.1 release carries exactly those five and no assets.win.json. Its contents are a
    # vpk-internal index of what to upload ([{RelativeFileName,Type}] for Delta/Full/Portable), not a channel
    # asset. So it must be filtered from the INVENTORY, not promoted to a sixth definition: the other three
    # call sites (the SHA-256 manifest, the remote draft's assets, the downloaded assets) legitimately hold
    # five, and requiring a sixth would fail every one of them in the opposite direction. Anything else
    # unrecognised still throws below.
    $localOnlyVpkArtifacts = @('assets.win.json')
    $assetList = @(
        $Assets |
            Where-Object { $_ } |
            Where-Object { $localOnlyVpkArtifacts -cnotcontains ([string]$_.Name) }
    )
    $definitions = @(
        [pscustomobject]@{ Label = 'Portable.zip'; Matches = { param($name) $name -like '*Portable*.zip' } },
        [pscustomobject]@{ Label = 'full.nupkg'; Matches = { param($name) $name -like '*-full.nupkg' } },
        [pscustomobject]@{ Label = 'delta.nupkg'; Matches = { param($name) $name -like '*-delta.nupkg' } },
        [pscustomobject]@{ Label = 'releases.win.json'; Matches = { param($name) $name -ceq 'releases.win.json' } },
        [pscustomobject]@{ Label = 'RELEASES'; Matches = { param($name) $name -ceq 'RELEASES' } }
    )

    $resolved = [System.Collections.Generic.List[object]]::new()
    foreach ($definition in $definitions) {
        $assetMatches = @($assetList | Where-Object { & $definition.Matches ([string]$_.Name) })
        if ($assetMatches.Count -ne 1) {
            throw "Expected exactly one Velopack $($definition.Label) asset; found $($assetMatches.Count)."
        }
        $resolved.Add($assetMatches[0])
    }

    $resolvedNames = @($resolved | ForEach-Object { [string]$_.Name })
    $unexpected = @($assetList | Where-Object { $resolvedNames -cnotcontains ([string]$_.Name) })
    if ($unexpected.Count -gt 0 -or $assetList.Count -ne $definitions.Count) {
        $unexpectedNames = @($unexpected | ForEach-Object { [string]$_.Name })
        throw "Velopack release contains unexpected or duplicate assets: $($unexpectedNames -join ', '). Expected only the five channel assets."
    }

    return @($resolved)
}

# The two channel indexes are REWRITTEN between pack and upload: `vpk pack` writes them, then
# `vpk upload github --merge` merges the local feed with the channel's remote feed and re-serializes before
# attaching. Byte-comparing what comes back against the pack-time manifest therefore fails by construction —
# and did, on 0.1.0-rc.5.0: all three content packages matched, releases.win.json did not (expected
# 1756888A…, got 1BD2ED67…), leaving a fully verified draft unpublishable.
#
# They are verified by Assert-VelopackChannelIndex instead, which is strictly stronger than the byte
# comparison ever was. Matching bytes only proved the feed was the one this run packed; it said nothing about
# what the feed POINTS AT. The semantic check proves the feed a tester's updater will read describes exactly
# the packages whose bytes this run verified — so a feed naming some other payload is caught, which a byte
# comparison against a stale local copy would have waved through.
$script:UploadRewrittenVelopackAssets = @('releases.win.json', 'RELEASES')

function Assert-VelopackAssetHash {
    param(
        [Parameter(Mandatory)][object[]]$Files,
        [Parameter(Mandatory)][object[]]$ExpectedAssets
    )

    $actualFiles = @(Get-ExpectedVelopackAsset -Assets $Files)
    $expected = @(Get-ExpectedVelopackAsset -Assets $ExpectedAssets)
    $verified = 0
    foreach ($file in $actualFiles) {
        # Skip only the indexes the upload step rewrites. The content packages — Portable.zip, full.nupkg and
        # delta.nupkg, i.e. every byte a tester actually installs — are still compared against the pack manifest.
        if ($script:UploadRewrittenVelopackAssets -ccontains ([string]$file.Name)) {
            continue
        }
        $expectedAsset = $expected | Where-Object Name -CEQ $file.Name | Select-Object -First 1
        $expectedHash = [string]$expectedAsset.Sha256
        if ($expectedHash -notmatch '^[0-9A-Fa-f]{64}$') {
            throw "Expected SHA-256 for Velopack asset '$($file.Name)' is missing or malformed."
        }
        $actualHash = (Get-FileHash $file.FullName -Algorithm SHA256).Hash
        if ($actualHash -ne $expectedHash) {
            throw "Velopack asset '$($file.Name)' SHA-256 mismatch (expected $expectedHash, got $actualHash)."
        }
        $verified++
    }

    # Guard the guard, with a CONSTANT rather than a count derived from the skip list: deriving it would rise in
    # step with the list, so adding a content package to the skip list would keep the two equal and verify nothing.
    # Get-ExpectedVelopackAsset admits exactly five assets, two of which are the rewritten indexes, so three
    # content packages must be hashed on every release — no more, no fewer.
    $contentPackageCount = 3
    if ($verified -ne $contentPackageCount) {
        throw "Byte-verified $verified Velopack content package(s), expected $contentPackageCount. The upload-rewritten skip list must never cover a content package."
    }
    Write-Host ">> Byte-verified $verified Velopack content package(s) against the pack manifest."
}

# Prove the channel indexes describe the packages actually attached to this release. Runs against the DOWNLOADED
# assets, so it validates what a tester's updater will really fetch — not a local copy of what we meant to send.
function Assert-VelopackChannelIndex {
    # SHA-1 is not a security choice here. Velopack's legacy RELEASES index states a SHA-1 per package, and the
    # check below recomputes exactly that stated value to hold the index against the file it names — any other
    # algorithm would compare nothing at all. This release's real integrity guarantee is the SHA-256 comparison
    # in Assert-VelopackAssetHash plus the SHA-256 fields of releases.win.json, both verified alongside it.
    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingBrokenHashAlgorithms', '',
        Justification = 'Recomputes the SHA-1 that Velopack''s RELEASES index itself states, to verify that index.')]
    param(
        [Parameter(Mandatory)][object[]]$Files,
        [Parameter(Mandatory)][string]$ExpectedVersion
    )

    $byName = @{}
    foreach ($file in $Files) {
        $byName[[string]$file.Name] = $file
    }

    # releases.win.json: the feed the Velopack client reads
    $feedFile = $byName['releases.win.json']
    if ($null -eq $feedFile) {
        throw "Velopack feed 'releases.win.json' is missing from the downloaded asset set."
    }
    $feed = Get-Content $feedFile.FullName -Raw | ConvertFrom-Json
    $feedEntries = @($feed.Assets | Where-Object { $_ })
    if ($feedEntries.Count -eq 0) {
        throw "Velopack feed 'releases.win.json' lists no assets — a tester's updater would find nothing to install."
    }

    $describedPackages = [System.Collections.Generic.List[string]]::new()
    foreach ($entry in $feedEntries) {
        $entryVersion = [string]$entry.Version
        if ($entryVersion -cne $ExpectedVersion) {
            throw "Velopack feed lists version '$entryVersion', but this release is '$ExpectedVersion'."
        }
        $entryFileName = [string]$entry.FileName
        $package = $byName[$entryFileName]
        if ($null -eq $package) {
            throw "Velopack feed references '$entryFileName', which is not attached to this release."
        }
        $packageHash = (Get-FileHash $package.FullName -Algorithm SHA256).Hash
        if ([string]$entry.SHA256 -ne $packageHash) {
            throw "Velopack feed claims SHA-256 $($entry.SHA256) for '$entryFileName', but the attached file hashes to $packageHash."
        }
        if ([long]$entry.Size -ne [long]$package.Length) {
            throw "Velopack feed claims size $($entry.Size) for '$entryFileName', but the attached file is $($package.Length) bytes."
        }
        $describedPackages.Add($entryFileName)
    }

    # The reverse direction matters just as much: a feed that simply omits the delta would pass every check above
    # while leaving an update path broken.
    foreach ($packageName in @($byName.Keys | Where-Object { $_ -like '*.nupkg' })) {
        if ($describedPackages -cnotcontains $packageName) {
            throw "Velopack feed does not describe '$packageName', so an updater would never fetch it."
        }
    }
    Write-Host ">> Velopack feed verified: $($feedEntries.Count) entries for $ExpectedVersion, each matching an attached package by SHA-256 and size."

    # RELEASES: the legacy index, one '<SHA1> <filename> <size>' line per package
    $legacyFile = $byName['RELEASES']
    if ($null -eq $legacyFile) {
        throw "Velopack legacy index 'RELEASES' is missing from the downloaded asset set."
    }
    # vpk writes this file with a UTF-8 BOM; strip it or the first SHA1 never matches the pattern below.
    $legacyLines = @(
        Get-Content $legacyFile.FullName |
            ForEach-Object { ([string]$_).Trim([char]0xFEFF).Trim() } |
            Where-Object { $_ }
    )
    if ($legacyLines.Count -eq 0) {
        throw "Velopack legacy index 'RELEASES' is empty."
    }
    foreach ($line in $legacyLines) {
        if ($line -notmatch '^([0-9A-Fa-f]{40})\s+(\S+)\s+([0-9]+)$') {
            throw "Velopack legacy index 'RELEASES' has an unparseable line: $line"
        }
        $legacySha1 = $Matches[1]
        $legacyName = $Matches[2]
        $legacySize = [long]$Matches[3]
        $package = $byName[$legacyName]
        if ($null -eq $package) {
            throw "Velopack legacy index references '$legacyName', which is not attached to this release."
        }
        $actualSha1 = (Get-FileHash $package.FullName -Algorithm SHA1).Hash
        if ($legacySha1 -ne $actualSha1) {
            throw "Velopack legacy index claims SHA-1 $legacySha1 for '$legacyName', but the attached file hashes to $actualSha1."
        }
        if ($legacySize -ne [long]$package.Length) {
            throw "Velopack legacy index claims size $legacySize for '$legacyName', but the attached file is $($package.Length) bytes."
        }
    }
    Write-Host ">> Velopack legacy index verified: $($legacyLines.Count) line(s), each matching an attached package by SHA-1 and size."
}

function Assert-VelopackManifestSource {
    param(
        [Parameter(Mandatory)][object]$Manifest,
        [Parameter(Mandatory)][string]$HeadCommit,
        [Parameter(Mandatory)][string]$Tag
    )

    if ([string]$Manifest.SourceCommit -cne $HeadCommit) {
        throw "Velopack manifest source commit '$($Manifest.SourceCommit)' does not match HEAD $HeadCommit. Refusing a stale same-version manifest."
    }
    if ([string]$Manifest.SourceTag -cne $Tag) {
        throw "Velopack manifest source tag '$($Manifest.SourceTag)' does not match required tag '$Tag'."
    }
}

function Invoke-VelopackPreviousReleaseDownload {
    param(
        [Parameter(Mandatory)][string]$RepositoryUrl,
        [Parameter(Mandatory)][string]$OutputDirectory,
        [Parameter(Mandatory)][string]$Token
    )

    dnx vpk@1.2.161 download github `
        --repoUrl $RepositoryUrl `
        --outputDir $OutputDirectory `
        --channel win `
        --pre `
        --token $Token
    if ($LASTEXITCODE -ne 0) {
        throw "Previous tester release download failed (exit code $LASTEXITCODE). This repository already has published tester releases, so packing without a delta base is not allowed."
    }
}

function Assert-VelopackPreviousReleaseSeed {
    param([Parameter(Mandatory)][string]$OutputDirectory)

    $previousFullPackages = @(Get-ChildItem -Path $OutputDirectory -Recurse -File -Filter '*-full.nupkg')
    if ($previousFullPackages.Count -eq 0) {
        throw "Velopack download produced no previous full.nupkg. This repository already has published tester releases, so this is not a first-release pack and must have a delta base."
    }
    if ($previousFullPackages.Count -ne 1) {
        throw "Expected exactly one previous full.nupkg in the clean Velopack output directory; found $($previousFullPackages.Count)."
    }

    Write-Host ">> Previous Velopack release seeded for delta generation: $($previousFullPackages[0].Name)"
}

git rev-parse --is-inside-work-tree 2>$null | Out-Null
Assert-LastExitCode "Git repository check"

$dirtyPaths = @(git status --porcelain=v1 --untracked-files=all)
Assert-LastExitCode "Git clean-tree check"
if ($dirtyPaths.Count -gt 0) {
    throw "Refusing to package a dirty working tree. Commit or remove all changes first.`n$($dirtyPaths -join "`n")"
}

$canonicalTesterRepo = "https://github.com/w0rldx/XE-Local-AI-Engine.Tester-App"
$canonicalSourceRepo = "https://github.com/w0rldx/XE-Local-AI-Engine.Source.git"
if ($TesterRepo.TrimEnd('/') -ne $canonicalTesterRepo) {
    throw "TesterRepo must be the canonical tester repository: $canonicalTesterRepo"
}
# Normalise ONCE and use the normalised value everywhere below. The gate above compares a .TrimEnd('/')ed
# value, so "…/Tester-App/" passes it — deriving the slug from the raw parameter then yielded
# "w0rldx/XE-Local-AI-Engine.Tester-App/", which gh rejects only AFTER the full build/test/publish/pack.
$TesterRepo = $TesterRepo.TrimEnd('/')
$repoSlug = ($TesterRepo -replace '^https://github.com/', '')

# Version: single source of truth is eng/ReleaseVersion.props
$projectVersion = Get-ProjectVersion
if ($Version -and $Version -ne $projectVersion) {
    throw "Requested version '$Version' does not match eng/ReleaseVersion.props version '$projectVersion'."
}
$Version = $projectVersion
if ($Version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z]+(?:\.[0-9A-Za-z]+)*)?$') {
    throw "Project version '$Version' is not valid SemVer."
}

$tag = "v$Version"
$headCommit = git rev-parse HEAD
Assert-LastExitCode "HEAD resolution"

$targetTagCommit = git rev-list -n 1 $tag 2>$null
if ($LASTEXITCODE -eq 0) {
    if ($targetTagCommit -ne $headCommit) {
        throw "Tag '$tag' already exists at $targetTagCommit, not at HEAD $headCommit."
    }
}

$releaseTagsAtHead = @(git tag --points-at HEAD --list "v*")
Assert-LastExitCode "HEAD tag check"
if ($releaseTagsAtHead.Count -gt 0 -and $releaseTagsAtHead -notcontains $tag) {
    throw "HEAD has release tag(s) '$($releaseTagsAtHead -join "', '")', but the project version requires '$tag'."
}
if (-not $SkipUpload -and $releaseTagsAtHead -notcontains $tag) {
    throw "Uploading requires HEAD to carry the exact release tag '$tag'. Use -SkipUpload for a pre-tag package rehearsal."
}

if ($PublishDraft) {
    if ($SkipUpload) {
        throw "-PublishDraft and -SkipUpload cannot be combined."
    }
    if ($ExpectedPortableSha256 -notmatch '^[0-9A-Fa-f]{64}$') {
        throw "-PublishDraft requires the SHA-256 recorded after smoke-testing the draft Portable.zip."
    }

    if (-not (Test-Path RELEASE_NOTES.md -PathType Leaf)) {
        throw "RELEASE_NOTES.md is required to publish the draft."
    }

    Assert-RemoteSourceTagAtHead -Tag $tag -HeadCommit $headCommit -RepositoryUrl $canonicalSourceRepo

    $assetManifestPath = Join-Path "publish\dist" "XE-Local-AI-Engine-$Version-win.sha256.json"
    if (-not (Test-Path $assetManifestPath -PathType Leaf)) {
        throw "Velopack SHA-256 manifest is missing: $assetManifestPath. Publish the draft from the same verified pack output that created it."
    }
    $assetManifest = Get-Content $assetManifestPath -Raw | ConvertFrom-Json
    if ($assetManifest.Version -ne $Version) {
        throw "Velopack SHA-256 manifest version '$($assetManifest.Version)' does not match '$Version'."
    }
    Assert-VelopackManifestSource -Manifest $assetManifest -HeadCommit $headCommit -Tag $tag
    $expectedVelopackAssets = @(Get-ExpectedVelopackAsset -Assets @($assetManifest.Assets))
    $expectedPortableAsset = $expectedVelopackAssets | Where-Object Name -Like '*Portable*.zip' | Select-Object -First 1
    if ($expectedPortableAsset.Sha256 -ne $ExpectedPortableSha256) {
        throw "The smoke-tested Portable.zip SHA-256 does not match the verified pack manifest for version '$Version'."
    }

    $draft = Find-GitHubRelease -ReleaseVersion $Version -RepositorySlug $repoSlug
    if ($null -eq $draft -or -not $draft.isDraft) {
        throw "Release for version '$Version' must exist as a draft before publication (looked for tags 'v$Version' and '$Version')."
    }
    # The remote tag may be bare or v-prefixed; every gh call below must use the tag that actually exists.
    $remoteTag = $draft.tagName

    $null = Get-ExpectedVelopackAsset -Assets @($draft.assets)

    $remoteArtifactDir = Join-Path ([IO.Path]::GetTempPath()) "xe-local-ai-engine-remote-artifact-$([Guid]::NewGuid().ToString('N'))"
    try {
        New-Item -ItemType Directory -Path $remoteArtifactDir | Out-Null
        gh release download $remoteTag `
            --repo $repoSlug `
            --dir $remoteArtifactDir
        Assert-LastExitCode "Remote Velopack asset download"

        $downloadedVelopackAssets = @(Get-ExpectedVelopackAsset -Assets @(Get-ChildItem -Path $remoteArtifactDir -File))
        Assert-VelopackAssetHash -Files $downloadedVelopackAssets -ExpectedAssets $expectedVelopackAssets
        Assert-VelopackChannelIndex -Files $downloadedVelopackAssets -ExpectedVersion $Version
        $downloadedPortable = $downloadedVelopackAssets | Where-Object Name -Like '*Portable*.zip' | Select-Object -First 1
        $remotePortableHash = (Get-FileHash $downloadedPortable.FullName -Algorithm SHA256).Hash
        if ($remotePortableHash -ne $ExpectedPortableSha256) {
            throw "The Portable.zip attached to draft '$remoteTag' does not match the smoke-tested SHA-256."
        }
    }
    finally {
        if (Test-Path $remoteArtifactDir) {
            Remove-Item -Path $remoteArtifactDir -Recurse -Force
        }
    }

    gh release edit $remoteTag --repo $repoSlug --draft=false --notes-file RELEASE_NOTES.md
    Assert-LastExitCode "GitHub draft publication"
    Write-Host ">> Published smoke-tested draft $remoteTag after verifying all five Velopack asset SHA-256 digests (Portable $remotePortableHash)."
    exit 0
}

if (-not $env:VPK_TOKEN) {
    throw "VPK_TOKEN is not set. `$env:VPK_TOKEN = '<github token>'. It is required to download the previous release from the private tester repository, including for -SkipUpload packs."
}

# Client-ID policy remains the sole -SkipUpload credential relaxation. A SUPPLIED id is always validated
# (a placeholder is an error, not an absence); an ABSENT id is tolerated only for a rehearsal, which then
# bakes no client ID at all — AppUpdateChannelOptions.IsConfigured stays false, the updater ships inert
# rather than placeholder-configured, and the artifact is stamped non-shippable below.
$hasGitHubAppClientId = -not [string]::IsNullOrWhiteSpace($GitHubAppClientId)
if ($hasGitHubAppClientId) {
    if ($GitHubAppClientId -match '^(REPLACE_|CHANGE_ME|TODO)' -or
        $GitHubAppClientId -notmatch '^Iv[0-9A-Za-z.]{14,}$') {
        throw "GitHubAppClientId '$GitHubAppClientId' is not a real GitHub App client ID (expected an Iv... client ID; never an App ID or placeholder)."
    }
}
elseif (-not $SkipUpload) {
    throw "A real GitHub App client ID is required to upload. Pass -GitHubAppClientId or set XE_TESTER_GITHUB_APP_CLIENT_ID (expected an Iv... client ID; never an App ID or placeholder)."
}

$isRehearsalPackage = $SkipUpload -and -not $hasGitHubAppClientId
$rehearsalMarkerName = "REHEARSAL-DO-NOT-SHIP.txt"

Write-Host ">> Packing version $Version (tag $tag)"
if ($isRehearsalPackage) {
    Write-Warning "No GitHub App client ID supplied: building a REHEARSAL package. Its in-app updater is inert and it carries a $rehearsalMarkerName marker. Do not distribute it."
}

# 1. Release validation + SPA build
Push-Location XE-Local-AI-Engine.Client.React
$createdReleaseEnv = $false
try {
    $viteEnvironmentConflicts = @(Get-ViteReleaseEnvironmentConflict -FrontendDirectory (Get-Location).Path)
    if ($viteEnvironmentConflicts.Count -gt 0) {
        throw "Refusing to build with local Vite environment overrides that can influence production output:`n$($viteEnvironmentConflicts -join "`n")"
    }

    git ls-files --error-unmatch -- .env.template | Out-Null
    Assert-LastExitCode "Committed Vite release environment contract check"
    Copy-Item .env.template .env
    $createdReleaseEnv = $true
    Write-Host ">> Materialized the committed .env.template as the isolated production Vite environment."

    pnpm install --frozen-lockfile
    Assert-LastExitCode "pnpm install"
    pnpm run lint
    Assert-LastExitCode "Frontend lint"
    pnpm run openapi:check
    Assert-LastExitCode "Frontend OpenAPI drift check"
    pnpm run licenses:check
    Assert-LastExitCode "Frontend third-party license check"
    pnpm run test:coverage:check
    Assert-LastExitCode "Frontend tests and coverage gate"
    pnpm audit --prod --audit-level=high
    Assert-LastExitCode "Frontend production dependency audit"
    pnpm run build
    Assert-LastExitCode "Frontend build"
}
finally {
    if ($createdReleaseEnv -and (Test-Path .env -PathType Leaf)) {
        Remove-Item .env -Force
    }
    Pop-Location
}

dotnet restore XE-Local-AI-Engine.slnx
Assert-LastExitCode "Backend restore"
$nugetAuditOutput = @(dotnet package list `
    --project XE-Local-AI-Engine.slnx `
    --vulnerable `
    --include-transitive `
    --format json `
    --no-restore)
Assert-LastExitCode "Backend NuGet vulnerability audit"
$nugetAudit = ($nugetAuditOutput -join "`n") | ConvertFrom-Json
# Every level filters out $null before counting. `dotnet package list --vulnerable` omits the `frameworks`
# key entirely from a project with no vulnerabilities, and @($null).Count is 1 in PowerShell — NOT 0. Without
# the Where-Object guards each clean project yields two phantom entries (one per missing package collection)
# whose @($package.vulnerabilities).Count is @($null).Count = 1, so a perfectly clean solution "fails" the
# audit with one null-filled row per project and the release never reaches the SPA build.
$vulnerablePackages = @(
    foreach ($project in @($nugetAudit.projects | Where-Object { $_ })) {
        foreach ($framework in @($project.frameworks | Where-Object { $_ })) {
            $frameworkPackages = @($framework.topLevelPackages) + @($framework.transitivePackages)
            foreach ($package in @($frameworkPackages | Where-Object { $_ })) {
                $packageVulnerabilities = @($package.vulnerabilities | Where-Object { $_ })
                if ($packageVulnerabilities.Count -gt 0) {
                    [pscustomobject]@{
                        Project = $project.path
                        Package = $package.id
                        Version = $package.resolvedVersion
                        Vulnerabilities = $packageVulnerabilities
                    }
                }
            }
        }
    }
)
if ($vulnerablePackages.Count -gt 0) {
    $summary = $vulnerablePackages | ConvertTo-Json -Depth 6
    throw "Backend NuGet vulnerability audit found vulnerable packages:`n$summary"
}
dotnet build XE-Local-AI-Engine.slnx --configuration Release --no-restore
Assert-LastExitCode "Backend Release build"

# Non-UTC time-zone exposure — the local equivalent of TZ=Europe/Berlin in
# .github/workflows/build-and-test.yml. Setting $env:TZ here would do nothing (.NET only honours TZ on
# Unix), so the machine's zone is asserted instead: on a UTC box the off-by-offset class of bug the CI
# variable exists to catch (CapabilityReporterTests / RunningModelSnapshotMapper) re-hides silently.
$testTimeZone = [System.TimeZoneInfo]::Local
$testUtcOffset = $testTimeZone.GetUtcOffset([DateTimeOffset]::Now)
if ($testUtcOffset -eq [TimeSpan]::Zero -and -not $AllowUtcTestTimeZone) {
    throw "Backend tests must run in a non-UTC time zone to expose off-by-offset bugs, but the local zone '$($testTimeZone.Id)' is currently at UTC+00:00. Set the machine zone (e.g. tzutil /s ""W. Europe Standard Time"") or pass -AllowUtcTestTimeZone to accept the reduced coverage."
}
Write-Host ">> Backend tests run in time zone '$($testTimeZone.Id)' (current UTC offset $testUtcOffset)."

$testOutputPath = Join-Path ([IO.Path]::GetTempPath()) "xe-local-ai-engine-backend-tests-$([Guid]::NewGuid().ToString('N')).log"
try {
    # Tee-Object keeps the run streaming to the console (a human watches this) while capturing it for the
    # hollow-gate grep below.
    dotnet test XE-Local-AI-Engine.slnx --configuration Release --no-build --max-parallel-test-modules 1 |
        Tee-Object -FilePath $testOutputPath
    Assert-LastExitCode "Backend tests"

    # Hollow-gate guard, ported from .github/workflows/build-and-test.yml (this script is the
    # manual packager; CI runs the same guard). MTP always emits a "Passed!" or "Failed!" summary per suite that ran. If zero
    # suites enrol, the output carries no summary line and `dotnet test` still exits 0 — this catches that
    # silent green before it becomes a released package.
    if (-not (Test-Path $testOutputPath -PathType Leaf) -or
        -not (Select-String -Path $testOutputPath -Pattern 'Passed!|Failed!' -Quiet)) {
        throw "Backend tests produced no test-suite summary — zero test projects enrolled. Check project names or the TestingPlatformDotnetTestSupport property in Directory.Build.props."
    }
    Write-Host ">> Backend test summary markers found (test projects really enrolled)."
}
finally {
    Remove-Item $testOutputPath -Force -ErrorAction SilentlyContinue
}

# 2. Publish framework-dependent Windows engine, native shell and Velopack launcher.
# The publish directory is wiped FIRST because `dotnet publish` never removes stale files from it, and the app
# writes runtime state next to its own executable. Running the published exe straight out of this directory —
# a manual smoke test — leaves artifacts behind that the next pack silently ships:
#   - logs\        ResolveLogFileDirectory (LoggerExtensions.cs) uses NodeData:Directory, which ONLY desktop mode
#                  layers in; a non-desktop run falls back to ContentRootPath = the exe's own folder. That is how
#                  0.1.0-rc.5.0 shipped a maintainer log containing G:\Repos\... source paths and a stack trace.
#   - dead-letter-queue\  FileDeadLetterStore roots on AppContext.BaseDirectory UNCONDITIONALLY and calls
#                  Directory.CreateDirectory in its constructor, so every launch recreates it regardless of mode.
# Both are pure write-sinks that recreate themselves on demand, so deleting them cannot break a tester install.
# The same ContentRootPath fallback also governs dp-keys\ (ConfigureServices.cs) and, behind the desktop flag,
# node.sqlite / node.key — so the next stray run could leak real secrets rather than just paths. Wiping the
# directory removes the accumulation mechanism itself instead of blacklisting today's known offenders.
#
# Only the publish leaf is cleared: incremental state lives in obj\ and bin\<config>\<tfm>\<rid>\, so this forces
# a fresh output copy, not a full rebuild. Nothing carries content across runs — every consumer below (the SPA
# check, the update-config rewrite, the rehearsal marker, and `vpk pack --packDir`) reads only what this publish
# produces.
$publishDir = "XE-Local-AI-Engine.Client\bin\Release\net10.0\win-x64\publish"
if (Test-Path $publishDir) {
    Remove-Item -Path $publishDir -Recurse -Force
    Write-Host ">> Cleared the previous publish output so no stale runtime state can ride into the package."
}

dotnet publish XE-Local-AI-Engine.Client\XE-Local-AI-Engine.Client.csproj `
    --configuration Release `
    -p:PublishProfile=win-x64 `
    -p:UpdateChannel=tester
Assert-LastExitCode "dotnet publish engine"

dotnet publish XE-Local-AI-Engine.Desktop\XE-Local-AI-Engine.Desktop.csproj `
    --configuration Release `
    -p:PublishProfile=win-x64 `
    --output $publishDir
Assert-LastExitCode "dotnet publish desktop"

dotnet publish XE-Local-AI-Engine.Cli\XE-Local-AI-Engine.Cli.csproj `
    --configuration Release `
    -p:PublishProfile=win-x64 `
    --output $publishDir
Assert-LastExitCode "dotnet publish terminal client"

dotnet publish XE-Local-AI-Engine.WindowsLauncher\XE-Local-AI-Engine.WindowsLauncher.csproj `
    --configuration Release `
    -p:PublishProfile=win-x64 `
    --output $publishDir
Assert-LastExitCode "dotnet publish launcher"

& "$PSScriptRoot/../scripts/tests/windows-framework-launcher-smoke.ps1" -PublishDirectory $publishDir
# The portable zip has no Windows uninstall entry; this script is how a user removes the data folder. It lands
# beside the launcher, i.e. in current\ of the packed zip.
function Copy-UninstallScript {
    param([Parameter(Mandatory)][string] $PublishRoot, [Parameter(Mandatory)][string] $PublishDirectory)
    $staged = Join-Path $PublishDirectory 'uninstall-xe-local-ai-engine.ps1'
    Copy-Item -LiteralPath (Join-Path $PublishRoot 'windows/uninstall-xe-local-ai-engine.ps1') -Destination $staged -Force
    return $staged
}
$null = Copy-UninstallScript -PublishRoot $PSScriptRoot -PublishDirectory $publishDir


foreach ($required in @("$publishDir\wwwroot\index.html", "$publishDir\wwwroot\assets")) {
    if (-not (Test-Path $required)) {
        throw "SPA missing from publish output: $required — packing would ship a blank page."
    }
}
Write-Host ">> Publish output verified (SPA present)."

# Tripwire for runtime state that must never ship. The wipe above removes the accumulation mechanism; this catches
# anything created DURING this run (a smoke test added between publish and pack, or a new code path that writes
# beside the executable). It fails the build rather than deleting quietly: a silent scrub is how the original leak
# stayed invisible, and a maintainer who sees this throw learns the publish directory was executed in.
#
# These patterns cover three classes. State and secrets: logs and the dead-letter queue leak host paths, while
# dp-keys / node.sqlite / node.key / *.enc would leak real secrets. A used checkout's local data: directories and files
# a node writes under the project, which got past its Remove lists. Debug artifacts: production SPA builds emit no
# source maps, so a *.map here means the bundle was built with them. A strict allow-list of expected
# filenames would be stronger still, but authoring one requires a captured inventory of a real win-x64 publish; add
# it here once that inventory exists rather than guessing at it and failing a release on a legitimate file.
$forbiddenPublishArtifacts = @(
    @{ Pattern = "logs";             Reason = "log output from running the app in the publish directory (leaks host paths)" },
    @{ Pattern = "dead-letter-queue"; Reason = "dead-letter queue created beside the executable on every launch" },
    @{ Pattern = "dp-keys";          Reason = "Data Protection key ring" },
    @{ Pattern = "*.sqlite";         Reason = "node database" },
    @{ Pattern = "*.sqlite-wal";     Reason = "node database write-ahead log" },
    @{ Pattern = "*.sqlite-shm";     Reason = "node database shared memory" },
    @{ Pattern = "node.key";         Reason = "node encryption key" },
    @{ Pattern = "*.enc";            Reason = "encrypted secret store (HF token, GitHub token, provider credentials)" },
    @{ Pattern = "desktop-port.txt"; Reason = "persisted desktop loopback port" },
    @{ Pattern = "*.log";            Reason = "log file" },
    @{ Pattern = "*.map";            Reason = "source map (debug artifact; production builds emit none)" },
    @{ Pattern = "training"; Reason = "local data from a used checkout, past the project's Remove lists" },
    @{ Pattern = "runtime"; Reason = "local data from a used checkout, past the project's Remove lists" },
    @{ Pattern = "external-apps"; Reason = "local data from a used checkout, past the project's Remove lists" },
    @{ Pattern = "model-lab"; Reason = "local data from a used checkout, past the project's Remove lists" },
    @{ Pattern = "strata-models"; Reason = "private Strata model registrations and load checks" },
    @{ Pattern = "models"; Reason = "local data from a used checkout, past the project's Remove lists" },
    @{ Pattern = "backups"; Reason = "local data from a used checkout, past the project's Remove lists" },
    @{ Pattern = "knowledge-base"; Reason = "local data from a used checkout, past the project's Remove lists" },
    @{ Pattern = "generated-images"; Reason = "local data from a used checkout, past the project's Remove lists" },
    @{ Pattern = "uploaded-files"; Reason = "local data from a used checkout, past the project's Remove lists" },
    @{ Pattern = "agent-home-state"; Reason = "local data from a used checkout, past the project's Remove lists" },
    @{ Pattern = "development"; Reason = "local data from a used checkout, past the project's Remove lists" },
    @{ Pattern = "dev-workflows"; Reason = "local data from a used checkout, past the project's Remove lists" },
    @{ Pattern = "work-sessions"; Reason = "local data from a used checkout, past the project's Remove lists" },
    @{ Pattern = "swarms"; Reason = "local data from a used checkout, past the project's Remove lists" },
    @{ Pattern = "benchmarks"; Reason = "local data from a used checkout, past the project's Remove lists" },
    @{ Pattern = "tmp"; Reason = "local data from a used checkout, past the project's Remove lists" },
    @{ Pattern = "model-catalog-remote-cache.json"; Reason = "local data from a used checkout, past the project's Remove lists" },
    @{ Pattern = "training-scripts/**/test_*.py"; Reason = "Python test module (repository only, never shipped)" }
)
$leakedArtifacts = [System.Collections.Generic.List[string]]::new()
foreach ($forbidden in $forbiddenPublishArtifacts) {
    # "<dir>/**/<name>" matches <name> under <dir> only, as in package-rc.sh.
    $searchRoot = $publishDir
    $filter = $forbidden.Pattern
    if ($filter.Contains('/**/')) {
        $searchRoot = Join-Path $publishDir ($filter -replace '/\*\*/.*$', '')
        $filter = Split-Path $filter -Leaf
        if (-not (Test-Path $searchRoot -PathType Container)) { continue }
    }
    foreach ($match in @(Get-ChildItem -Path $searchRoot -Recurse -Force -Filter $filter -ErrorAction SilentlyContinue)) {
        $relativePath = $match.FullName.Substring((Resolve-Path $publishDir).Path.Length).TrimStart('\')
        $leakedArtifacts.Add("$relativePath — $($forbidden.Reason)")
    }
}
if ($leakedArtifacts.Count -gt 0) {
    throw @"
Runtime state or debug artifacts found in the publish output. Packing would ship them to testers:

$($leakedArtifacts -join "`n")

Runtime state means the application was executed from '$publishDir'. Never run the published executable in place —
it writes logs, queues and (in desktop mode) its database and keys next to itself. Delete that directory and
re-run this script. Smoke-test the packed Portable.zip instead, which is what testers actually receive.
A *.map means the SPA was built with source maps; rebuild it without them. A used checkout's local data means an
entry is missing from the Client project's Remove lists; add it there. A test_*.py means the Client project's
training-scripts Content exclude was lost.
"@
}
if (-not (Test-Path (Join-Path $publishDir "training-scripts/train.py") -PathType Leaf)) {
    throw "$publishDir/training-scripts/train.py is missing: the training runtime did not ship."
}
Write-Host ">> Publish output carries no runtime state, local checkout data, source maps or Python tests, and the training runtime."

$publishedUpdateConfigPath = Join-Path $publishDir "appsettings.AppUpdate.json"
if (-not (Test-Path $publishedUpdateConfigPath -PathType Leaf)) {
    throw "Published app-update config is missing: $publishedUpdateConfigPath"
}
$publishedUpdateConfig = Get-Content $publishedUpdateConfigPath -Raw | ConvertFrom-Json
# [string] coercion first: a missing GitHubRepositoryUrl key makes the property $null, and calling
# .TrimEnd() on it throws "cannot call a method on a null-valued expression" instead of the real message.
$publishedRepositoryUrl = ([string]$publishedUpdateConfig.AppUpdate.GitHubRepositoryUrl).TrimEnd('/')
if ($publishedUpdateConfig.AppUpdate.Channel -ne "tester" -or
    $publishedRepositoryUrl -ne $canonicalTesterRepo) {
    throw "Published app-update config does not target the canonical tester channel/repository (channel '$($publishedUpdateConfig.AppUpdate.Channel)', repo '$publishedRepositoryUrl')."
}
if ($hasGitHubAppClientId) {
    $publishedUpdateConfig.AppUpdate.GitHubAppClientId = $GitHubAppClientId
    $publishedUpdateConfig | ConvertTo-Json -Depth 10 | Set-Content $publishedUpdateConfigPath -Encoding utf8
    $publishedUpdateConfigText = Get-Content $publishedUpdateConfigPath -Raw
    if ($publishedUpdateConfigText -match '(?i)(REPLACE_|CHANGE_ME|TODO)' -or
        [string]::IsNullOrWhiteSpace((ConvertFrom-Json $publishedUpdateConfigText).AppUpdate.GitHubAppClientId)) {
        throw "Published app-update config still contains a placeholder or empty GitHub App client ID."
    }
    Write-Host ">> Published tester update config verified (canonical repo, supplied client ID, no placeholders)."
}
else {
    # Rehearsal: bake NO client ID. The committed tester config already ships an empty one, so the only thing
    # to prove is that nothing placeholder-shaped survives — an empty id leaves IsConfigured false (honestly
    # disabled), whereas a REPLACE_ value would be config-shaped garbage.
    $publishedUpdateConfigText = Get-Content $publishedUpdateConfigPath -Raw
    if ($publishedUpdateConfigText -match '(?i)(REPLACE_|CHANGE_ME|TODO)') {
        throw "Published app-update config contains placeholder text: $publishedUpdateConfigPath"
    }
    if (-not [string]::IsNullOrWhiteSpace((ConvertFrom-Json $publishedUpdateConfigText).AppUpdate.GitHubAppClientId)) {
        throw "Rehearsal package must bake no GitHub App client ID, but the published config already carries one."
    }
    Write-Host ">> Rehearsal update config verified (canonical repo, no client ID baked, no placeholders) — updater is inert."
}

# Every OTHER appsettings*.json in the publish output must be placeholder-free too. appsettings.AppUpdate.json
# is excluded because it was already fully validated above (both branches already reject a REPLACE_/CHANGE_ME/
# TODO marker anywhere in that file) — checking it again here would duplicate, not extend, that guard.
#
# Mirrors the broader scan in publish/package-rc.sh's assert_app_config_sane (grep -rlE over every
# appsettings*.json except AppUpdate's), which this script never had: only the app-update config was checked,
# so a placeholder or committed secret in the base appsettings.json would ship to testers silently.
$allAppSettingsFiles = @(Get-ChildItem -Path $publishDir -Recurse -File -Filter 'appsettings*.json')
$otherAppSettingsFiles = @($allAppSettingsFiles | Where-Object Name -CNE 'appsettings.AppUpdate.json')
Write-Host ">> Scanning $($otherAppSettingsFiles.Count) other appsettings*.json file(s) for placeholders ($($allAppSettingsFiles.Count) total in publish output)."
$placeholderAppSettings = [System.Collections.Generic.List[string]]::new()
foreach ($configFile in $otherAppSettingsFiles) {
    $configText = Get-Content $configFile.FullName -Raw
    if ($configText -match '(?i)(REPLACE_|CHANGE_ME|TODO)') {
        $relativePath = $configFile.FullName.Substring((Resolve-Path $publishDir).Path.Length).TrimStart('\')
        $placeholderAppSettings.Add($relativePath)
    }
}
if ($placeholderAppSettings.Count -gt 0) {
    throw "Placeholder configuration would ship to testers. These appsettings*.json files still contain a REPLACE_/CHANGE_ME/TODO marker:`n$($placeholderAppSettings -join "`n")"
}
Write-Host ">> All other appsettings*.json files in the publish output are placeholder-free."

# Stamp/clear the non-shippable marker. `dotnet publish` does not clean stale files out of the publish
# directory, so a marker left by an earlier rehearsal must be removed on a real run or it would ride along
# into a shipped Portable.zip.
$rehearsalMarkerPath = Join-Path $publishDir $rehearsalMarkerName
if ($isRehearsalPackage) {
    Set-Content -Path $rehearsalMarkerPath -Encoding utf8 -Value @(
        "REHEARSAL BUILD — DO NOT DISTRIBUTE",
        "",
        "Version:  $Version",
        "Built:    $([DateTimeOffset]::Now.ToString('u'))",
        "",
        "This package was produced by publish/package-tester-win.ps1 -SkipUpload with no GitHub App",
        "client ID, so no update credential is baked in and the in-app updater is permanently inert.",
        "It exists to rehearse the packaging steps only. Rebuild with -GitHubAppClientId to ship."
    )
    Write-Host ">> Stamped $rehearsalMarkerName into the publish output."
}
elseif (Test-Path $rehearsalMarkerPath -PathType Leaf) {
    Remove-Item $rehearsalMarkerPath -Force
    Write-Host ">> Removed a stale $rehearsalMarkerName left by an earlier rehearsal."
}

# 3. Release notes (pinned git-cliff)
$gcVersion = "2.14.2"
$gcSha = "6ECE2112B3F4AF462190ECBEA4AEB1315FFF6AF415629B597F84319073C31131"  # x86_64-pc-windows-msvc.zip
$gcZip = "git-cliff-$gcVersion-x86_64-pc-windows-msvc.zip"
$gcCacheDir = Join-Path ([IO.Path]::GetTempPath()) "xe-local-ai-engine-git-cliff-$gcVersion"
$gcZipPath = Join-Path $gcCacheDir $gcZip
New-Item -ItemType Directory -Path $gcCacheDir -Force | Out-Null
if (-not (Test-Path $gcZipPath -PathType Leaf)) {
    Invoke-WebRequest "https://github.com/orhun/git-cliff/releases/download/v$gcVersion/$gcZip" -OutFile $gcZipPath
}
$actualGcSha = (Get-FileHash $gcZipPath -Algorithm SHA256).Hash
if ($actualGcSha -ne $gcSha) {
    throw "git-cliff checksum mismatch for cached archive '$gcZipPath' (expected $gcSha, got $actualGcSha)."
}
$gcExtractDir = Join-Path $gcCacheDir "git-cliff-$gcVersion"
Expand-Archive $gcZipPath -DestinationPath $gcExtractDir -Force
$gcExe = Get-ChildItem -Path $gcExtractDir -Recurse -Filter git-cliff.exe | Select-Object -First 1 -ExpandProperty FullName
if (-not $gcExe) { throw "git-cliff.exe not found under $gcExtractDir" }

if ($releaseTagsAtHead -contains $tag) {
    & $gcExe --latest --strip header -o RELEASE_NOTES.md
} else {
    & $gcExe --unreleased --tag $tag --strip header -o RELEASE_NOTES.md
}
if (-not (Select-String -Path RELEASE_NOTES.md -Pattern '^### ' -Quiet)) {
    throw "RELEASE_NOTES.md has no commit sections — empty range. Check tags/branch."
}
Write-Host ">> Release notes:"
Get-Content RELEASE_NOTES.md

# 4. Pack
# Velopack's documented delta flow is download -> pack -> upload. Download into an isolated seed directory,
# validate exactly one prior full package, then copy only that delta base into a clean pack directory. This
# keeps downloaded feed metadata or stale local files from being mistaken for assets produced by this run.
# -SkipUpload still performs the authenticated private-repository download and builds the complete five-asset
# set; it may omit only the client ID and skips only the final upload.
$velopackSeedDir = Join-Path "Releases" "package-tester-seed-$Version"
$velopackOutputDir = Join-Path "Releases" "package-tester-win-$Version"
foreach ($directory in @($velopackSeedDir, $velopackOutputDir)) {
    if (Test-Path $directory) {
        Remove-Item -Path $directory -Recurse -Force
    }
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
}
Invoke-VelopackPreviousReleaseDownload `
    -RepositoryUrl $TesterRepo `
    -OutputDirectory $velopackSeedDir `
    -Token $env:VPK_TOKEN
Assert-VelopackPreviousReleaseSeed -OutputDirectory $velopackSeedDir
$previousFullPackage = Get-ChildItem -Path $velopackSeedDir -Recurse -File -Filter '*-full.nupkg' | Select-Object -First 1
Copy-Item -Path $previousFullPackage.FullName -Destination $velopackOutputDir
$previousFullPackageName = $previousFullPackage.Name

dnx vpk@1.2.161 pack `
    --outputDir $velopackOutputDir `
    --packId XE-Local-AI-Engine `
    --packVersion $Version `
    --packDir $publishDir `
    --mainExe XE-Local-AI-Engine.WindowsLauncher.exe `
    --channel win `
    --releaseNotes RELEASE_NOTES.md `
    --noInst
Assert-LastExitCode "vpk pack"

$currentPackFiles = @(
    Get-ChildItem -Path $velopackOutputDir -Recurse -File |
        Where-Object Name -CNE $previousFullPackageName
)
$packedVelopackAssets = @(Get-ExpectedVelopackAsset -Assets $currentPackFiles)
$portableArtifact = $packedVelopackAssets | Where-Object Name -Like '*Portable*.zip' | Select-Object -First 1
$portableHash = (Get-FileHash $portableArtifact.FullName -Algorithm SHA256).Hash
$assetManifestPath = Join-Path "publish\dist" "XE-Local-AI-Engine-$Version-win.sha256.json"
$assetManifestDirectory = Split-Path -Parent $assetManifestPath
New-Item -ItemType Directory -Path $assetManifestDirectory -Force | Out-Null
$assetManifest = [ordered]@{
    Version = $Version
    SourceCommit = $headCommit
    SourceTag = $tag
    Assets = @(
        $packedVelopackAssets | ForEach-Object {
            [ordered]@{
                Name = $_.Name
                Sha256 = (Get-FileHash $_.FullName -Algorithm SHA256).Hash
            }
        }
    )
}
$assetManifest | ConvertTo-Json -Depth 4 | Set-Content $assetManifestPath -Encoding utf8
Write-Host ">> Portable artifact: $($portableArtifact.FullName)"
Write-Host ">> Portable SHA-256: $portableHash"
Write-Host ">> Velopack SHA-256 manifest: $assetManifestPath"

if ($SkipUpload) {
    if ($isRehearsalPackage) {
        Write-Warning "Rehearsal package built (updater inert, $rehearsalMarkerName inside). NOT shippable — rebuild with -GitHubAppClientId for a real tester release."
    }
    Write-Host ">> -SkipUpload: package built, not uploaded. Done."
    exit 0
}

# 5. Upload as draft + notes safety net
$existingRelease = Find-GitHubRelease -ReleaseVersion $Version -RepositorySlug $repoSlug
if ($null -ne $existingRelease -and -not $existingRelease.isDraft) {
    throw "Release '$($existingRelease.tagName)' for version '$Version' is already published. Refusing to merge untested assets into the live update feed."
}
# Merge into the existing draft's own tag when there is one; otherwise create the v-prefixed tag.
$uploadTag = if ($null -ne $existingRelease) { $existingRelease.tagName } else { $tag }

dnx vpk@1.2.161 upload github `
    --outputDir $velopackOutputDir `
    --repoUrl $TesterRepo `
    --token $env:VPK_TOKEN `
    --channel win `
    --pre `
    --merge `
    --tag $uploadTag
Assert-LastExitCode "vpk upload"

$uploadedRelease = Find-GitHubRelease -ReleaseVersion $Version -RepositorySlug $repoSlug
if ($null -eq $uploadedRelease -or -not $uploadedRelease.isDraft) {
    throw "Velopack upload did not leave a draft release for version '$Version'. Refusing to continue."
}

gh release edit $uploadedRelease.tagName --repo $repoSlug --notes-file RELEASE_NOTES.md
Assert-LastExitCode "gh release edit (notes may be stale on the release)"

Write-Host ">> Tester release $($uploadedRelease.tagName) uploaded as a DRAFT to $TesterRepo with release notes."
Write-Host ">> Smoke-test the exact Portable.zip above, then publish without rebuilding:"
Write-Host "   .\publish\package-tester-win.ps1 -PublishDraft -ExpectedPortableSha256 $portableHash"
