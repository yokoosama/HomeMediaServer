$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$publicDirectory = Join-Path $root '.media-server-update/public'
[IO.Directory]::CreateDirectory($publicDirectory) | Out-Null

$version = @{ commit = $null; tag = $null; modified = $false }
if ((Test-Path -LiteralPath (Join-Path $root '.git')) -and (Get-Command git -ErrorAction SilentlyContinue)) {
    $commit = git -C $root rev-parse --verify HEAD
    if ($LASTEXITCODE -ne 0) { throw 'Could not identify the deployed Git commit.' }
    $version.commit = $commit

    $tag = git -C $root tag --points-at HEAD | Select-Object -First 1
    if ($LASTEXITCODE -ne 0) { throw 'Could not read the deployed Git tag.' }
    $version.tag = $tag

    $changes = git -C $root status --porcelain
    if ($LASTEXITCODE -ne 0) { throw 'Could not check the working tree for local changes.' }
    $version.modified = [bool]$changes
}

$destination = Join-Path $publicDirectory 'version.json'
$temporary = "$destination.tmp"
$utf8 = New-Object System.Text.UTF8Encoding($false)
[IO.File]::WriteAllText($temporary, ($version | ConvertTo-Json -Compress), $utf8)
if ([IO.File]::Exists($destination)) {
    [IO.File]::Replace($temporary, $destination, [NullString]::Value)
}
else {
    [IO.File]::Move($temporary, $destination)
}
