function Get-MediaReleaseSource($root) {
    $branch = git -C $root branch --show-current
    if ($LASTEXITCODE -ne 0) { return }
    $remote = $null
    if ($branch) {
        $remote = git -C $root for-each-ref '--format=%(upstream:remotename)' "refs/heads/$branch"
    }
    if (-not $remote) { $remote = 'origin' }
    $url = git -C $root remote get-url -- $remote 2>$null
    if ($LASTEXITCODE -eq 0 -and
        $url -match '^(?:https://github[.]com/|git@github[.]com:|ssh://git@github[.]com/)([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+?)(?:[.]git)?/?$') {
        return @{ repository = $Matches[1]; remote = $remote }
    }
}

function Test-MediaReleaseTag($tag) {
    return $tag -cmatch '^v(0|[1-9][0-9]*)[.](0|[1-9][0-9]*)[.](0|[1-9][0-9]*)$'
}

function Get-LatestMediaReleaseTag($repository) {
    try {
        $release = Invoke-RestMethod -Uri "https://api.github.com/repos/$repository/releases/latest" `
            -Headers @{ Accept = 'application/vnd.github+json' } `
            -UserAgent 'HomeMediaServer' -TimeoutSec 15
    }
    catch {
        if ($_.Exception.Response -and [int]$_.Exception.Response.StatusCode -eq 404) { return }
        throw
    }
    if ($release.draft -or $release.prerelease -or -not (Test-MediaReleaseTag $release.tag_name)) {
        throw 'GitHub did not return a stable release with a vX.Y.Z tag.'
    }
    return $release.tag_name
}

function Sync-MediaRelease($root, $remote, $tag) {
    if (-not (Test-MediaReleaseTag $tag)) { throw 'Invalid release tag.' }
    $changes = git -C $root status --porcelain
    if ($LASTEXITCODE -ne 0) { throw 'Git could not read this working tree.' }
    if ($changes) { throw 'Working tree has local changes. Commit them before updating.' }

    $tagRef = "refs/tags/$tag"
    Invoke-UpdateCommand 'Fetching release tag' 'git' @('-C', $root, 'fetch', '--no-tags', '--', $remote, "${tagRef}:$tagRef")
    $revision = git -C $root rev-parse --verify "$tagRef^{commit}"
    if ($LASTEXITCODE -ne 0) { throw 'Git could not resolve the release commit.' }
    $current = git -C $root rev-parse --verify HEAD
    if ($LASTEXITCODE -ne 0) { throw 'Git could not resolve the current commit.' }
    if ($current -eq $revision) { return $revision }

    git -C $root merge-base --is-ancestor $revision $current
    if ($LASTEXITCODE -eq 0) { return }
    if ($LASTEXITCODE -ne 1) { throw 'Git could not compare the current commit with the release.' }

    Invoke-UpdateCommand 'Applying release commit' 'git' @('-C', $root, 'merge', '--ff-only', $revision)
    return $revision
}
