#Requires -Version 5.1
<#
.SYNOPSIS
    Release numbers: set one, check one, build with one, confirm one is in UAT and tag it.

.DESCRIPTION
    The same script is in SM-Portal and Reporting-Service; scripts/release.config.psd1 holds what differs between them.
    Rules and procedure: see the runbook named in release.config.psd1 (Runbook).

    prepare  Asks for the release number, suggesting one from the commits since the last release. Sets it in
             Directory.Build.props (and frontend/package.json), files the changelog's Unreleased section under it,
             asks which release of the other repo it needs (SM-Portal), runs the tests and makes the release commit.
    check    Read-only. Says whether this commit can be built for UAT, and why not.
             With -PullRequest: checks a branch against its base (the pull request check in CI).
    publish  The build for UAT. Refuses a stale or spent number and offers prepare instead; refuses uncommitted work.
             Builds, checks that the page and the backend carry the number and this commit, then tags the commit
             (locally; confirm pushes it).
    confirm  After the deploy: compares the version UAT shows with the release, checks the other repo's release
             against Requires (SM-Portal), then tags the deployed commit if needed and pushes the tag.

.EXAMPLE
    .\scripts\Release.ps1 prepare
.EXAMPLE
    .\scripts\Release.ps1 publish -Output C:\Deploy\SM-Portal-Release
.EXAMPLE
    .\scripts\Release.ps1 confirm
.EXAMPLE
    .\scripts\Release.ps1 check -PullRequest -Base origin/master
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0, Mandatory = $true)]
    [ValidateSet('prepare', 'check', 'publish', 'confirm')]
    [string] $Action,

    # prepare / publish: the release number (X.Y.Z). Asked for when left out.
    [string] $Version,

    # prepare, SM-Portal: the oldest release of the other repo this one needs (X.Y.Z, or none). Asked for when left
    # out and the changelog's Requires line names no release.
    [string] $Requires,

    # publish: where the backend is published. Default: publish\ in the repo (git-ignored).
    [string] $Output,

    # publish: run "npm ci" before the frontend build.
    [switch] $Install,

    # confirm: the version UAT shows, for example "0.3.0+3e4ed9e" or "v0.3.0 (3e4ed9e)". Asked for when left out.
    [string] $Deployed,

    # confirm, SM-Portal: the other repo's version UAT shows. Asked for when left out.
    [string] $DeployedRequires,

    # check: compare this branch with its base, as a pull request would be.
    [switch] $PullRequest,

    # The base branch, for -PullRequest and for suggesting a number when nothing is tagged yet.
    [string] $Base = 'origin/master',

    # prepare: skip the tests.
    [switch] $SkipTests,

    # Answer yes to every confirmation. Numbers and versions are still checked.
    [switch] $Yes
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

$Root = Split-Path -Parent $PSScriptRoot
$Config = Import-PowerShellDataFile (Join-Path $PSScriptRoot 'release.config.psd1')
$PropsPath = Join-Path $Root 'Directory.Build.props'
$ChangelogPath = Join-Path $Root 'CHANGELOG.md'
$FrontendDir = $null
$PackagePath = $null
if ($Config.Frontend) {
    $FrontendDir = Join-Path $Root $Config.Frontend
    $PackagePath = Join-Path $FrontendDir 'package.json'
}
$Utf8NoBom = New-Object System.Text.UTF8Encoding $false
$Today = (Get-Date).ToString('yyyy-MM-dd')

# ---------------------------------------------------------------- output

function Write-Step([string] $Text) { Write-Host ''; Write-Host $Text -ForegroundColor Cyan }
function Write-Ok([string] $Text) { Write-Host "  ok    $Text" -ForegroundColor Green }
function Write-Warn([string] $Text) { Write-Host "  warn  $Text" -ForegroundColor Yellow }
function Write-Fail([string] $Text) { Write-Host "  FAIL  $Text" -ForegroundColor Red }
function Write-Info([string] $Text) { Write-Host "        $Text" }

function Read-Answer([string] $Prompt, [string] $Default) {
    $answer = Read-Host $Prompt
    if ([string]::IsNullOrWhiteSpace($answer)) { return $Default }
    return $answer.Trim()
}

function Confirm-Step([string] $Prompt) {
    if ($Yes) { return $true }
    $answer = Read-Host "$Prompt [y/N]"
    return ($answer -match '^(y|yes)$')
}

# ---------------------------------------------------------------- git

function Invoke-Git {
    $ErrorActionPreference = 'Continue'
    $out = & git -C $Root @args
    if ($LASTEXITCODE -ne 0) { throw "git $($args -join ' ') failed (exit $LASTEXITCODE)." }
    return $out
}

function Get-GitOrNull {
    $ErrorActionPreference = 'Continue'
    $out = & git -C $Root @args 2>$null
    if ($LASTEXITCODE -ne 0) { return $null }
    return $out
}

function Get-GitFile([string] $Commit, [string] $Path) {
    $out = Get-GitOrNull show "${Commit}:$Path"
    if ($null -eq $out) { return $null }
    return (@($out) -join "`n")
}

# ---------------------------------------------------------------- versions and files

function ConvertTo-Version([string] $Text) {
    if ([string]::IsNullOrWhiteSpace($Text)) { return $null }
    $m = [regex]::Match($Text.Trim(), '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$')
    if (-not $m.Success) { return $null }
    return [version]::new([int] $m.Groups[1].Value, [int] $m.Groups[2].Value, [int] $m.Groups[3].Value)
}

function Get-PropsVersion([string] $Text) {
    if (-not $Text) { return $null }
    $m = [regex]::Match($Text, '<Version>\s*([^<\s]+)\s*</Version>')
    if ($m.Success) { return $m.Groups[1].Value }
    return $null
}

function Get-PackageVersion([string] $Text) {
    if (-not $Text) { return $null }
    $m = [regex]::Match($Text, '"version"\s*:\s*"([^"]+)"')
    if ($m.Success) { return $m.Groups[1].Value }
    return $null
}

function Read-Changelog([string] $Text) {
    if (-not $Text) { $Text = '' }
    $lines = @($Text -split "`r?`n")
    $unreleased = -1
    $releases = @()
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match '^##\s+Unreleased\s*$') {
            if ($unreleased -lt 0) { $unreleased = $i }
        }
        elseif ($lines[$i] -match '^##\s+(\d+\.\d+\.\d+)\b') {
            $releases += [pscustomobject]@{ Version = $Matches[1]; Line = $i }
        }
    }
    $latest = $null
    if ($releases.Count -gt 0) { $latest = $releases[0] }
    $body = ''
    if ($unreleased -ge 0) { $body = @(Get-SectionLines $lines $unreleased) -join "`n" }
    $newline = "`n"
    if ($Text.Contains("`r`n")) { $newline = "`r`n" }
    return [pscustomobject]@{
        Lines          = $lines
        Newline        = $newline
        UnreleasedLine = $unreleased
        UnreleasedBody = $body.Trim()
        Latest         = $latest
        Releases       = $releases
    }
}

# The lines under the heading at $Start, up to the next "## " heading.
# Like every list-returning function here, callers wrap the result in @().
function Get-SectionLines([string[]] $Lines, [int] $Start) {
    $section = @()
    for ($j = $Start + 1; $j -lt $Lines.Count; $j++) {
        if ($Lines[$j] -match '^##\s') { break }
        $section += $Lines[$j]
    }
    return $section
}

function Get-RequiredRelease([string[]] $SectionLines) {
    if (-not $Config.Requires) { return $null }
    $name = [regex]::Escape($Config.Requires)
    foreach ($line in $SectionLines) {
        if ($line -match '^\s*-\s*\*\*Requires:\*\*' -and $line -match "$name\s+(\d+\.\d+\.\d+)") { return $Matches[1] }
    }
    return $null
}

function Set-FileText([string] $Path, [string] $Text) { [IO.File]::WriteAllText($Path, $Text, $Utf8NoBom) }

# ---------------------------------------------------------------- what counts as a change people get

function Test-CodePath([string] $Path) {
    $p = $Path -replace '\\', '/'
    foreach ($prefix in $Config.CodePaths) { if ($p.StartsWith($prefix)) { return $true } }
    return $false
}

# Code that ships, so a changelog line is due. Markdown and tests don't ship.
function Test-ShippedPath([string] $Path) {
    if (-not (Test-CodePath $Path)) { return $false }
    if ($Path -match '\.md$') { return $false }
    if ($Path -match '\.test\.[jt]sx?$') { return $false }
    if ($Path -match '(^|/)(__tests__|e2e)/') { return $false }
    return $true
}

# "<short> <subject>" of each commit in $Range that changes shipped code.
function Get-ShippedCommits([string] $Range) {
    $result = @()
    $current = $null
    $ships = $false
    foreach ($line in @(Get-GitOrNull log '--format=@@%h %s' --name-only $Range)) {
        if (-not $line) { continue }
        if ($line.StartsWith('@@')) {
            if ($current -and $ships) { $result += $current }
            $current = $line.Substring(2)
            $ships = $false
        }
        elseif (Test-ShippedPath $line) { $ships = $true }
    }
    if ($current -and $ships) { $result += $current }
    return $result
}

# ---------------------------------------------------------------- state

function Get-ReleaseTags {
    $tags = @()
    foreach ($name in @(Get-GitOrNull tag --list 'v*')) {
        if (-not $name) { continue }
        $v = ConvertTo-Version ($name -replace '^v', '')
        if ($v) { $tags += [pscustomobject]@{ Name = $name; Version = $v } }
    }
    return @($tags | Sort-Object Version -Descending)
}

function Get-TreeState {
    $tracked = @(); $untrackedCode = @(); $untrackedOther = @()
    foreach ($line in @(Invoke-Git status --porcelain --untracked-files=all)) {
        if (-not $line) { continue }
        $path = $line.Substring(3)
        if ($path -match ' -> ') { $path = ($path -split ' -> ')[-1] }
        $path = $path.Trim('"')
        if ($line.StartsWith('??')) {
            if (Test-CodePath $path) { $untrackedCode += $path } else { $untrackedOther += $path }
        }
        else { $tracked += $path }
    }
    return [pscustomobject]@{ Tracked = $tracked; UntrackedCode = $untrackedCode; UntrackedOther = $untrackedOther }
}

function Get-State {
    $version = Get-PropsVersion ([IO.File]::ReadAllText($PropsPath))
    $package = $null
    if ($PackagePath) { $package = Get-PackageVersion ([IO.File]::ReadAllText($PackagePath)) }
    $tags = @(Get-ReleaseTags)
    $highest = $null
    if ($tags.Count -gt 0) { $highest = $tags[0] }
    $tagCommit = $null
    if ($version) { $tagCommit = Get-GitOrNull rev-list -n 1 "v$version" }
    return [pscustomobject]@{
        Version    = $version
        VersionObj = (ConvertTo-Version $version)
        Package    = $package
        Changelog  = (Read-Changelog ([IO.File]::ReadAllText($ChangelogPath)))
        Head       = [string] (Invoke-Git rev-parse HEAD)
        Short      = [string] (Invoke-Git rev-parse --short=7 HEAD)
        Tags       = $tags
        Highest    = $highest
        TagCommit  = $tagCommit
    }
}

# Rules that hold on every commit: the number is valid, its files agree, and the changelog's newest release is it.
function Get-FileProblems($State) {
    $problems = @()
    if (-not $State.Version) { $problems += 'Directory.Build.props has no <Version>.' }
    elseif (-not $State.VersionObj) { $problems += "Directory.Build.props: '$($State.Version)' is not a release number (X.Y.Z)." }
    if ($PackagePath -and $State.Package -ne $State.Version) {
        $problems += "$($Config.Frontend)/package.json says $($State.Package) and Directory.Build.props says $($State.Version). Release.ps1 prepare sets both."
    }
    $cl = $State.Changelog
    if ($cl.UnreleasedLine -lt 0) { $problems += 'CHANGELOG.md has no "## Unreleased" section.' }
    if (-not $cl.Latest) { $problems += 'CHANGELOG.md has no release section ("## X.Y.Z").' }
    elseif ($cl.Latest.Version -ne $State.Version) {
        $problems += "CHANGELOG.md's newest release is $($cl.Latest.Version), but the number is $($State.Version). Release.ps1 prepare sets both."
    }
    return $problems
}

# Why building this commit for UAT needs a new release number first.
function Get-ReleaseNeeds($State) {
    $needs = @()
    if ($State.Changelog.UnreleasedBody) {
        $needs += 'CHANGELOG.md lists changes under Unreleased that no release number covers yet.'
    }
    if ($State.TagCommit -and $State.TagCommit -ne $State.Head) {
        $needs += "v$($State.Version) is spent: it was built from $($State.TagCommit.Substring(0, 7)), and this commit is $($State.Short)."
    }
    elseif (-not $State.TagCommit -and $State.Highest -and $State.VersionObj -and $State.VersionObj -lt $State.Highest.Version) {
        $needs += "v$($State.Version) is lower than $($State.Highest.Name), which is already released."
    }
    return $needs
}

function Get-TreeProblems($Tree) {
    $problems = @()
    if ($Tree.Tracked.Count -gt 0) {
        $problems += "Uncommitted changes: $($Tree.Tracked -join ', '). Commit or discard them; a build must come from a commit."
    }
    if ($Tree.UntrackedCode.Count -gt 0) {
        $problems += "Untracked files the build would include: $($Tree.UntrackedCode -join ', '). Commit, delete or ignore them."
    }
    return $problems
}

# The last commit that changed the release number, and the shipped-code commits after it.
function Get-CommitsAfterRelease {
    $bump = Get-GitOrNull log -1 --format=%H -G '<Version>' HEAD '--' 'Directory.Build.props'
    if (-not $bump) { return @() }
    return @(Get-ShippedCommits "$bump..HEAD")
}

# ---------------------------------------------------------------- suggest a number

function Get-Suggestion($State) {
    $current = $State.VersionObj
    if ($State.Highest -and $State.Highest.Version -gt $current) { $current = $State.Highest.Version }

    $range = $null
    $since = Get-GitOrNull describe --tags --abbrev=0 --match 'v[0-9]*' HEAD
    if ($since) { $range = "$since..HEAD" }
    elseif (Get-GitOrNull rev-parse --verify --quiet $Base) { $range = "$Base..HEAD" }

    $subjects = @()
    $bodies = ''
    if ($range) {
        $subjects = @(@(Get-GitOrNull log --format=%s $range) | Where-Object { $_ })
        $bodies = (@(Get-GitOrNull log --format=%B $range) -join "`n")
    }

    $level = 0   # 1 patch, 2 minor, 3 major
    foreach ($s in $subjects) {
        if (-not $s -or $s -match '^chore\(release\)') { continue }
        if ($s -match '^[a-z]+(\([^)]*\))?!:') { $level = [Math]::Max($level, 3) }
        elseif ($s -match '^feat(\([^)]*\))?:') { $level = [Math]::Max($level, 2) }
        else { $level = [Math]::Max($level, 1) }
    }
    if ($bodies -match 'BREAKING CHANGE') { $level = 3 }

    $why = switch ($level) {
        3 { 'a breaking change (! or BREAKING CHANGE)' }
        2 { 'new features (feat)' }
        1 { 'fixes and other changes, no feat' }
        default { 'no commits to judge from' }
    }
    if ($level -eq 0) { $level = 2 }
    if ($level -eq 3 -and $current.Major -eq 0) { $level = 2; $why += '; below 1.0, a MINOR carries it' }

    $next = switch ($level) {
        3 { [version]::new($current.Major + 1, 0, 0) }
        2 { [version]::new($current.Major, $current.Minor + 1, 0) }
        default { [version]::new($current.Major, $current.Minor, $current.Build + 1) }
    }
    return [pscustomobject]@{ Version = $next.ToString(); Why = $why; Range = $range; Subjects = $subjects }
}

# ---------------------------------------------------------------- prepare

function Invoke-Prepare {
    $state = Get-State
    Write-Step "Prepare a $($Config.Name) release"

    $problems = @(Get-FileProblems $state)
    $tree = Get-TreeState
    if ($tree.Tracked.Count -gt 0) {
        $problems += "Uncommitted changes: $($tree.Tracked -join ', '). The release commit holds only the number and the changelog."
    }
    if ($problems.Count -gt 0) { foreach ($p in $problems) { Write-Fail $p }; throw 'Fix the above, then run prepare again.' }

    $cl = $state.Changelog
    if (-not $cl.UnreleasedBody) {
        Write-Fail 'Nothing under "## Unreleased" in CHANGELOG.md.'
        throw 'Write what this release brings people under ## Unreleased, commit it, then run prepare again.'
    }

    $lastTag = 'none yet'
    if ($state.Highest) { $lastTag = "$($state.Highest.Name) at $((Get-GitOrNull rev-list -n 1 $state.Highest.Name).Substring(0, 7))" }
    Write-Info "Current number: $($state.Version)    Highest release tag: $lastTag"

    $suggestion = Get-Suggestion $state
    if ($suggestion.Range) {
        Write-Info "Commits in $($suggestion.Range): $($suggestion.Subjects.Count)"
        foreach ($s in ($suggestion.Subjects | Select-Object -First 25)) { Write-Info "  $s" }
        if ($suggestion.Subjects.Count -gt 25) { Write-Info "  ... and $($suggestion.Subjects.Count - 25) more" }
    }
    Write-Info ''
    Write-Info 'Unreleased, as it will be filed:'
    foreach ($line in ($cl.UnreleasedBody -split "`n")) { Write-Info "  | $line" }
    Write-Info ''

    $number = $Version
    if (-not $number) { $number = Read-Answer "Release number [$($suggestion.Version), for $($suggestion.Why)]" $suggestion.Version }
    $new = ConvertTo-Version $number
    if (-not $new) { throw "'$number' is not a release number (X.Y.Z, digits only)." }
    if ($state.VersionObj -and $new -le $state.VersionObj) { throw "$number is not higher than the current $($state.Version)." }
    if ($state.Highest -and $new -le $state.Highest.Version) { throw "$number is not higher than $($state.Highest.Name), already released." }
    if (Get-GitOrNull rev-parse --verify --quiet "refs/tags/v$number") { throw "Tag v$number already exists; a number is never reused." }

    # The changelog: Requires (SM-Portal), then file Unreleased under the number.
    $lines = [System.Collections.Generic.List[string]]::new()
    foreach ($l in $cl.Lines) { $lines.Add($l) }
    $sectionEnd = $cl.UnreleasedLine + 1
    while ($sectionEnd -lt $lines.Count -and $lines[$sectionEnd] -notmatch '^##\s') { $sectionEnd++ }

    if ($Config.Requires) {
        $name = $Config.Requires
        $at = -1
        for ($i = $cl.UnreleasedLine + 1; $i -lt $sectionEnd; $i++) {
            if ($lines[$i] -match '^\s*-\s*\*\*Requires:\*\*') { $at = $i; break }
        }
        $old = $null
        if ($at -ge 0) { $old = ($lines[$at] -replace '^\s*-\s*\*\*Requires:\*\*\s*', '').Trim() }
        if ($old -and $old -match "$([regex]::Escape($name))\s+\d+\.\d+\.\d+") {
            Write-Ok "Requires: $old"
        }
        else {
            if ($old) { Write-Info "Requires line: $old" }
            $needed = $Requires
            if (-not $needed) { $needed = Read-Answer "Oldest $name release this one needs (X.Y.Z; Enter if it needs none)" '' }
            if ($needed -eq 'none') { $needed = '' }
            if ($needed) {
                if (-not (ConvertTo-Version $needed)) { throw "'$needed' is not a release number (X.Y.Z)." }
                $text = "- **Requires:** $name $needed or later"
                if ($old) { $text += ': ' + ($old -replace "^$([regex]::Escape($name))\s*", '') }
                else { $text += '.' }
                if ($at -ge 0) { $lines[$at] = $text }
                else {
                    $last = $sectionEnd - 1
                    while ($last -gt $cl.UnreleasedLine -and [string]::IsNullOrWhiteSpace($lines[$last])) { $last-- }
                    $lines.Insert($last + 1, $text)
                }
                Write-Ok "Requires: $name $needed or later"
            }
            elseif ($old) { Write-Warn "The Requires line names no $name release, so confirm can't check the pairing." }
        }
    }
    $lines.Insert($cl.UnreleasedLine + 1, '')
    $lines.Insert($cl.UnreleasedLine + 2, "## $number - $Today")

    $files = @('Directory.Build.props', 'CHANGELOG.md')
    if ($PackagePath) { $files += "$($Config.Frontend)/package.json", "$($Config.Frontend)/package-lock.json" }
    if (-not (Confirm-Step "Release v$number`: set the number, file the changelog, run the tests and commit $($files -join ', ')?")) {
        throw 'Stopped; nothing changed.'
    }

    $propsText = [IO.File]::ReadAllText($PropsPath)
    Set-FileText $PropsPath (([regex] '(<Version>\s*)[^<\s]+(\s*</Version>)').Replace($propsText, ('${1}' + $number + '${2}'), 1))
    Set-FileText $ChangelogPath ($lines -join $cl.Newline)
    try {
        if ($PackagePath) {
            Push-Location $FrontendDir
            try { & npm version $number --no-git-tag-version | Out-Host; $code = $LASTEXITCODE } finally { Pop-Location }
            if ($code -ne 0) { throw "npm version $number failed." }
        }
        Write-Ok "Set $number in $($files -join ', ')"

        if ($SkipTests) { Write-Warn 'Tests skipped (-SkipTests).' }
        else {
            Write-Step 'Tests'
            foreach ($t in $Config.Tests) {
                Write-Info "$($t.Command) $($t.Arguments -join ' ')   (in $($t.Path))"
                Push-Location (Join-Path $Root $t.Path)
                try { & $t.Command @($t.Arguments) | Out-Host; $code = $LASTEXITCODE } finally { Pop-Location }
                if ($code -ne 0) { throw "Tests failed: $($t.Command) $($t.Arguments -join ' ')." }
            }
            Write-Ok 'Tests pass'
        }
    }
    catch {
        Write-Warn "Putting back $($files -join ', ')."
        Invoke-Git checkout '--' @files | Out-Null
        throw
    }

    Invoke-Git add '--' @files | Out-Null
    Invoke-Git commit -q -m "chore(release): v$number" -m "Release $number of $($Config.Name). What it brings: CHANGELOG.md." | Out-Null
    Write-Ok "Release commit $((Invoke-Git rev-parse --short=7 HEAD)): chore(release): v$number"
    return $number
}

# ---------------------------------------------------------------- check

function Invoke-PullRequestCheck {
    Write-Step "Pull request check: $($Config.Name), this branch against $Base"
    if (-not (Get-GitOrNull rev-parse --verify --quiet $Base)) { throw "Base '$Base' not found. Fetch it first (git fetch origin)." }
    $state = Get-State
    $problems = @(Get-FileProblems $state)

    $files = @(@(Invoke-Git diff --name-only "$Base...HEAD") | Where-Object { $_ })
    $shipped = @($files | Where-Object { Test-ShippedPath $_ })
    $messages = (@(Get-GitOrNull log --format=%B "$Base..HEAD") -join "`n")
    if ($shipped.Count -eq 0) { Write-Ok 'No shipped code changed, so no changelog line is due.' }
    elseif ($files -contains 'CHANGELOG.md') { Write-Ok "CHANGELOG.md updated ($($shipped.Count) shipped files changed)." }
    elseif ($messages -match '\[no changelog\]') { Write-Warn "No changelog line; a commit says [no changelog] ($($shipped.Count) shipped files changed)." }
    else {
        $problems += "Shipped code changed ($($shipped.Count) files, e.g. $($shipped[0])) but CHANGELOG.md didn't. Add a line under " +
            '## Unreleased saying what people get, or put [no changelog] in a commit message if they get nothing.'
    }

    $baseVersion = Get-PropsVersion (Get-GitFile $Base 'Directory.Build.props')
    if ($baseVersion -and $baseVersion -ne $state.Version) {
        $old = ConvertTo-Version $baseVersion
        if ($state.VersionObj -and $old -and $state.VersionObj -le $old) {
            $problems += "The release number goes from $baseVersion to $($state.Version); it must only go up."
        }
        if ($state.TagCommit) { $problems += "Tag v$($state.Version) already exists; a number is never reused." }
        if ($problems.Count -eq 0) { Write-Ok "Release number $baseVersion -> $($state.Version)" }
    }
    elseif ($state.Version) { Write-Ok "Release number unchanged ($($state.Version)); prepare sets it before a UAT build." }
    return $problems
}

function Invoke-Check([switch] $Quiet) {
    $state = Get-State
    $tree = Get-TreeState
    if (-not $Quiet) { Write-Step "Release check: $($Config.Name) $($state.Version) at $($state.Short)" }
    $problems = @(Get-FileProblems $state) + @(Get-TreeProblems $tree)
    $needs = @(Get-ReleaseNeeds $state)
    foreach ($p in $problems) { Write-Fail $p }
    foreach ($n in $needs) { Write-Fail "$n Run Release.ps1 prepare." }
    foreach ($f in $tree.UntrackedOther) { Write-Warn "Untracked, not part of the build: $f" }
    $after = @(Get-CommitsAfterRelease)
    if ($needs.Count -eq 0 -and $after.Count -gt 0) {
        Write-Warn "$($after.Count) commit(s) after the release commit change shipped code; they will ship as v$($state.Version):"
        foreach ($c in $after) { Write-Info "  $c" }
    }
    if ($problems.Count -eq 0 -and $needs.Count -eq 0) {
        $tagNote = 'not tagged yet'
        if ($state.TagCommit) { $tagNote = "tagged v$($state.Version) here" }
        Write-Ok "v$($state.Version) can be built from $($state.Short) ($tagNote)."
    }
    return [pscustomobject]@{ State = $state; Tree = $tree; Problems = $problems; Needs = $needs; After = $after }
}

# ---------------------------------------------------------------- publish

function Invoke-Publish {
    Write-Step "Publish $($Config.Name) for UAT"
    $result = Invoke-Check -Quiet
    if ($result.Problems.Count -gt 0) { throw 'Not built. Fix the above first.' }

    if ($result.Needs.Count -gt 0) {
        Write-Info 'This build needs a new release number first.'
        if (-not (Confirm-Step 'Prepare a release now?')) { throw 'Not built. Run Release.ps1 prepare, then publish.' }
        Invoke-Prepare | Out-Null
        $result = Invoke-Check -Quiet
        if ($result.Problems.Count -gt 0 -or $result.Needs.Count -gt 0) { throw 'Not built; the release is still not ready (see above).' }
    }
    elseif ($result.After.Count -gt 0) {
        if (-not (Confirm-Step "Build them as v$($result.State.Version) anyway? (No: add them to the changelog and prepare a new number)")) {
            throw 'Not built.'
        }
    }

    $state = $result.State
    $number = $state.Version
    Write-Step "Build v$number from $($state.Short)"

    if ($FrontendDir) {
        Push-Location $FrontendDir
        try {
            if ($Install) {
                & npm ci | Out-Host
                if ($LASTEXITCODE -ne 0) { throw 'npm ci failed.' }
            }
            & npm run build | Out-Host
            $code = $LASTEXITCODE
        }
        finally { Pop-Location }
        if ($code -ne 0) { throw 'npm run build failed.' }
        $stampPath = Join-Path $FrontendDir 'dist/version.json'
        if (-not (Test-Path $stampPath)) { throw "$stampPath was not written." }
        $stamp = Get-Content $stampPath -Raw | ConvertFrom-Json
        if ($stamp.version -ne $number -or $stamp.commit -ne $state.Short -or $stamp.dirty) {
            throw "The page is stamped $($stamp.version) $($stamp.commit) dirty=$($stamp.dirty); expected $number $($state.Short) dirty=False."
        }
        Write-Ok "Page: $($Config.Frontend)/dist, version.json $number $($state.Short), no local changes"
    }

    $out = $Output
    if (-not $out) { $out = Join-Path $Root 'publish' }
    & dotnet publish (Join-Path $Root $Config.PublishProject) -c Release -o $out | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
    $dll = Join-Path $out $Config.Assembly
    $stamped = (Get-Item $dll).VersionInfo.ProductVersion
    $m = [regex]::Match([string] $stamped, '^(\d+\.\d+\.\d+)\+([0-9a-f]{7,40})$')
    if (-not $m.Success -or $m.Groups[1].Value -ne $number -or -not $state.Head.StartsWith($m.Groups[2].Value.Substring(0, 7))) {
        throw "$($Config.Assembly) is stamped '$stamped'; expected $number+$($state.Short)."
    }
    Write-Ok "Backend: $out, $($Config.Assembly) $number+$($m.Groups[2].Value.Substring(0, 7))"

    if (-not $state.TagCommit) {
        Invoke-Git tag -a "v$number" -m "v$number`: built for UAT $Today" | Out-Null
        Write-Ok "Tagged v$number here (local). The number is now spent; confirm pushes the tag after the deploy."
    }
    else { Write-Ok "v$number was already tagged here." }

    Write-Step 'Next'
    Write-Info "1. Deploy as the runbook says ($($Config.Runbook))."
    Write-Info "2. Run: .\scripts\Release.ps1 confirm   (compares what UAT shows, then pushes the tag)"
}

# ---------------------------------------------------------------- confirm

function Invoke-Confirm {
    Write-Step "Confirm a $($Config.Name) release in UAT"
    $shown = $Deployed
    if (-not $shown) { $shown = Read-Answer "Version UAT shows, from $($Config.DeployedHint)" '' }
    if (-not $shown) { throw 'No version given.' }
    if ($shown -match 'dirty|local changes') { throw "UAT runs a build made from uncommitted changes ('$shown'). Rebuild with Release.ps1 publish." }
    $m = [regex]::Match($shown, 'v?(\d+\.\d+\.\d+)\s*(?:\+|\()\s*([0-9a-f]{7,40})')
    if (-not $m.Success) { throw "'$shown' doesn't read as a version: expected '0.3.0+3e4ed9e' or 'v0.3.0 (3e4ed9e)'." }
    $number = $m.Groups[1].Value
    $sha = $m.Groups[2].Value

    $commit = Get-GitOrNull rev-parse --verify --quiet "$sha^{commit}"
    if (-not $commit) { throw "Commit $sha isn't in this clone. git fetch origin, or it was built from a commit never pushed." }
    $commit = [string] $commit
    $short = $commit.Substring(0, 7)

    $atCommit = Get-PropsVersion (Get-GitFile $commit 'Directory.Build.props')
    if ($atCommit -ne $number) { throw "UAT says $number, but commit $short carries $atCommit. The build was stamped from other files." }
    $cl = Read-Changelog (Get-GitFile $commit 'CHANGELOG.md')
    if (-not $cl.Latest -or $cl.Latest.Version -ne $number) { throw "Commit $short's changelog has no $number release at the top; it wasn't made by prepare." }
    Write-Ok "UAT runs v$number from $short, and that commit carries $number and its changelog entry."

    $required = Get-RequiredRelease @(Get-SectionLines $cl.Lines $cl.Latest.Line)
    if ($Config.Requires) {
        if ($required) {
            $other = $DeployedRequires
            if (-not $other) { $other = Read-Answer "$($Config.Requires) version UAT shows, from $($Config.RequiresHint) (Enter to skip)" '' }
            $om = [regex]::Match([string] $other, '(\d+\.\d+\.\d+)')
            if (-not $om.Success) { Write-Warn "Pairing not checked: this release requires $($Config.Requires) $required or later." }
            elseif ((ConvertTo-Version $om.Groups[1].Value) -lt (ConvertTo-Version $required)) {
                throw "UAT runs $($Config.Requires) $($om.Groups[1].Value), but v$number requires $required or later. Deploy it first."
            }
            else { Write-Ok "$($Config.Requires) $($om.Groups[1].Value) meets Requires $required or later." }
        }
        else { Write-Warn "v$number's changelog names no $($Config.Requires) release under Requires; pairing not checked." }
    }

    $tagCommit = Get-GitOrNull rev-list -n 1 "v$number"
    if ($tagCommit -and $tagCommit -ne $commit) {
        throw "Tag v$number points at $(([string] $tagCommit).Substring(0, 7)), but UAT runs $short. One number, two builds: release a new number."
    }
    if (-not $tagCommit) {
        Invoke-Git tag -a "v$number" $commit -m "v$number`: deployed to UAT $Today" | Out-Null
        Write-Ok "Tagged v$number at $short."
    }
    if (Confirm-Step "Push tag v$number to origin?") {
        Invoke-Git push -q origin "v$number" | Out-Null
        Write-Ok "Pushed v$number. Tell the testers: their feedback now names this release."
    }
    else { Write-Warn "Not pushed. Later: git push origin v$number" }
}

# ---------------------------------------------------------------- main

try {
    switch ($Action) {
        'prepare' {
            $number = Invoke-Prepare
            Write-Step 'Next'
            Write-Info ".\scripts\Release.ps1 publish   (builds v$number for UAT)"
        }
        'check' {
            if ($PullRequest) {
                $problems = @(Invoke-PullRequestCheck)
                foreach ($p in $problems) { Write-Fail $p }
                if ($problems.Count -gt 0) { exit 1 }
            }
            else {
                $result = Invoke-Check
                if ($result.Problems.Count -gt 0 -or $result.Needs.Count -gt 0) { exit 1 }
            }
        }
        'publish' { Invoke-Publish }
        'confirm' { Invoke-Confirm }
    }
    exit 0
}
catch {
    Write-Host ''
    Write-Host "Stopped: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
