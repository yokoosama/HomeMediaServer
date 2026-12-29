$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../scripts/MediaRelease.ps1')

function Invoke-TestGit {
    $result = & git @args
    if ($LASTEXITCODE -ne 0) { throw "Git failed: $args" }
    return $result
}

function Invoke-UpdateCommand($stage, $program, $arguments) {
    & $program @arguments | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "$stage failed." }
}

function Invoke-RestMethod($Uri, $Headers, $UserAgent, $TimeoutSec) {
    if ($Uri -cne 'https://api.github.com/repos/example/media/releases/latest') {
        throw "Unexpected GitHub endpoint: $Uri"
    }
    return $script:mockRelease
}

function Assert-Equal($expected, $actual, $scenario) {
    if ($expected -cne $actual) { throw "${scenario}: expected '$expected', got '$actual'." }
}

function Assert-Fails([scriptblock]$action, $message) {
    try { & $action | Out-Null }
    catch {
        if ($_.Exception.Message -like "*$message*") { return }
        throw
    }
    throw "Expected failure containing '$message'."
}

$fixture = Join-Path ([IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString())
$remote = Join-Path $fixture 'remote'
$install = Join-Path $fixture 'install'
New-Item $fixture -ItemType Directory | Out-Null
try {
    Invoke-TestGit init -q -b main $remote
    Invoke-TestGit -C $remote config user.name 'Release Tests'
    Invoke-TestGit -C $remote config user.email 'tests@example.test'
    Invoke-TestGit -C $remote commit -q --allow-empty -m 'Initial'
    Invoke-TestGit clone -q --no-local $remote $install

    Invoke-TestGit -C $remote commit -q --allow-empty -m 'Stable release'
    $released = Invoke-TestGit -C $remote rev-parse HEAD
    Invoke-TestGit -C $remote tag -a v1.2.3 -m 'Stable release'
    Invoke-TestGit -C $remote commit -q --allow-empty -m 'Unreleased changes'
    $unreleased = Invoke-TestGit -C $remote rev-parse HEAD
    Invoke-TestGit -C $remote tag v1.2.4

    Invoke-TestGit -C $install remote set-url origin 'https://github.com/example/media.git'
    $source = Get-MediaReleaseSource $install
    Assert-Equal 'example/media' $source.repository 'Resolve the GitHub remote'
    Assert-Equal 'origin' $source.remote 'Use the configured Git remote'
    Invoke-TestGit -C $install remote set-url origin $remote

    $script:mockRelease = @{ tag_name = 'v1.2.3'; draft = $false; prerelease = $false }
    $tag = Get-LatestMediaReleaseTag $source.repository
    Assert-Equal 'v1.2.3' $tag 'Select the published release'
    Assert-Equal $released (Sync-MediaRelease $install $source.remote $tag) 'Apply the annotated release tag'
    Assert-Equal $released (Invoke-TestGit -C $install rev-parse HEAD) 'Leave unreleased changes off the installation'
    Assert-Equal 'v1.2.3' (Invoke-TestGit -C $install tag --list) 'Fetch only the published tag'
    Assert-Equal $released (Sync-MediaRelease $install $source.remote $tag) 'Retry the same version'

    $script:mockRelease.prerelease = $true
    Assert-Fails { Get-LatestMediaReleaseTag $source.repository } 'stable release'
    $script:mockRelease.prerelease = $false
    $script:mockRelease.draft = $true
    Assert-Fails { Get-LatestMediaReleaseTag $source.repository } 'stable release'
    Assert-Fails { Sync-MediaRelease $install origin 'main' } 'Invalid release tag'

    $dirty = Join-Path $install 'local.txt'
    Set-Content -LiteralPath $dirty -Value 'Local changes'
    Assert-Fails { Sync-MediaRelease $install origin $tag } 'local changes'
    Remove-Item -LiteralPath $dirty

    Invoke-TestGit -C $install fetch -q origin main
    Invoke-TestGit -C $install merge -q --ff-only $unreleased
    Assert-Equal $null (Sync-MediaRelease $install origin $tag) 'Skip an older release'
    Assert-Equal $unreleased (Invoke-TestGit -C $install rev-parse HEAD) 'Keep a newer installation intact'
    Invoke-TestGit -C $remote commit -q --allow-empty -m 'Next release'
    Invoke-TestGit -C $remote tag v1.2.5
    Invoke-TestGit -C $install config user.name 'Release Tests'
    Invoke-TestGit -C $install config user.email 'tests@example.test'
    Invoke-TestGit -C $install commit -q --allow-empty -m 'Diverged local commit'
    $diverged = Invoke-TestGit -C $install rev-parse HEAD
    Assert-Fails { Sync-MediaRelease $install origin v1.2.5 } 'Applying release commit failed'
    Assert-Equal $diverged (Invoke-TestGit -C $install rev-parse HEAD) 'Preserve a diverged local commit'

    Write-Output 'Release updater tests passed.'
}
finally {
    Remove-Item -LiteralPath $fixture -Recurse -Force
}
