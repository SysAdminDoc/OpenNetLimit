[CmdletBinding()]
param(
    # The version being released, as in Directory.Build.props. The tag is v<Version>.
    [Parameter(Mandatory)]
    [string]$Version,
    # The release notes, in Markdown.
    [Parameter(Mandatory)]
    [string]$NotesFile,
    # The files to attach: the setup, the ZIP and the .sha256 of each.
    [string[]]$Assets = @(),
    # Only checks the notes and the tag, so build-release.ps1 can refuse before it builds anything.
    [switch]$CheckOnly
)

# Publishes a release from a draft. Every asset goes on the draft first and is checked there, and
# only then is it published, so a repository with immutable releases turned on locks the tag and
# the assets the moment anyone can download them. The in-app updater trusts GitHub's digest of the
# setup, which a replaced asset would change.

$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$tag = "v$Version"

if (-not (Test-Path -LiteralPath $NotesFile -PathType Leaf) -or (Get-Item -LiteralPath $NotesFile).Length -eq 0) {
    throw "The release notes file is missing or empty: $NotesFile"
}

# The packages are built from HEAD, so the tag GitHub publishes them under has to point there.
$remote = @{}
foreach ($line in @(git -C $repoRoot ls-remote origin "refs/tags/$tag" "refs/tags/$tag^{}")) {
    $sha, $ref = $line -split '\s+', 2
    if ($ref) { $remote[$ref] = $sha }
}
if ($LASTEXITCODE -ne 0) { throw "Couldn't read the tags on origin." }
$tagged = if ($remote.ContainsKey("refs/tags/$tag^{}")) { $remote["refs/tags/$tag^{}"] } else { $remote["refs/tags/$tag"] }
if (-not $tagged) { throw "The tag $tag isn't on origin. Tag the release commit and push the tag first." }
$head = (git -C $repoRoot rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0) { throw "Couldn't read HEAD." }
if ($tagged -ne $head) { throw "The tag $tag on origin points at $tagged, not at HEAD ($head)." }

if ($CheckOnly) { return }

$names = @($Assets | ForEach-Object { [IO.Path]::GetFileName($_) } | Sort-Object)
if ($names.Count -ne 4) { throw "A release has four assets (the setup, the ZIP and their .sha256 files), not $($names.Count)." }
foreach ($asset in $Assets) {
    if (-not (Test-Path -LiteralPath $asset -PathType Leaf)) { throw "Missing release asset: $asset" }
}

Push-Location $repoRoot
try {
    gh release create $tag --draft --verify-tag --title $tag --notes-file $NotesFile @Assets
    if ($LASTEXITCODE -ne 0) { throw "gh couldn't create the draft release $tag." }

    $draft = gh release view $tag --json 'assets,isDraft' | Out-String
    if ($LASTEXITCODE -ne 0) { throw "gh couldn't read the draft release $tag. It's still a draft on GitHub." }
    $draft = $draft | ConvertFrom-Json
    $onDraft = @($draft.assets | ForEach-Object { $_.name } | Sort-Object)
    if (-not $draft.isDraft -or ($onDraft -join '|') -ne ($names -join '|')) {
        throw "The draft $tag isn't what was uploaded (draft: $($draft.isDraft), assets: $($onDraft -join ', ')). It's still a draft: fix or delete it on GitHub."
    }

    gh release edit $tag --draft=false
    if ($LASTEXITCODE -ne 0) { throw "gh couldn't publish the draft release $tag. It's still a draft on GitHub." }

    $published = gh api "repos/{owner}/{repo}/releases/tags/$tag" | Out-String
    if ($LASTEXITCODE -ne 0) { throw "Published $tag, but gh couldn't read it back." }
    $published = $published | ConvertFrom-Json
    if ($published.immutable -eq $true) {
        Write-Host "Published $tag. GitHub marks it immutable."
    }
    else {
        Write-Warning "Published $tag, but GitHub doesn't mark it immutable. Turn on immutable releases in the repository's settings."
    }
}
finally {
    Pop-Location
}
