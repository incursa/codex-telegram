param(
    [Parameter(Mandatory)]
    [string] $SourceRef,
    [string] $ProjectVersion,
    [string[]] $MergedTags,
    [int] $Distance = -1
)

$ErrorActionPreference = 'Stop'
$stable = '(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)'
if ($SourceRef.StartsWith('refs/tags/', [StringComparison]::Ordinal)) {
    if ($SourceRef -cnotmatch "^refs/tags/v($stable(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?)$") {
        throw "Expected a v-prefixed semantic version tag."
    }
    return $Matches[1]
}

if (!$ProjectVersion) {
    $project = [xml](Get-Content -LiteralPath (Join-Path $PSScriptRoot '../src/Incursa.Codex.Telegram/Incursa.Codex.Telegram.csproj') -Raw)
    $ProjectVersion = $project.Project.PropertyGroup.Version
}
if ($ProjectVersion -cnotmatch "^$stable$") {
    throw 'The application project must declare a stable three-part version.'
}
if ($SourceRef -cne 'refs/heads/main') {
    return $ProjectVersion
}

if (!$PSBoundParameters.ContainsKey('MergedTags')) {
    $MergedTags = @(git tag --merged HEAD --list 'v*')
    if ($LASTEXITCODE -ne 0) { throw 'Cannot determine the release tags reachable from the source commit.' }
}
$latest = $MergedTags | Where-Object { $_ -cmatch "^v$stable$" } |
    ForEach-Object { [version]$_.Substring(1) } | Sort-Object -Descending | Select-Object -First 1
if (!$latest) {
    return $ProjectVersion
}
if ($Distance -lt 0) {
    $count = git rev-list --first-parent --count "v$latest..HEAD"
    if ($LASTEXITCODE -ne 0 -or $count -notmatch '^[0-9]+$') { throw 'Cannot measure main history since the last release.' }
    $Distance = [int]$count
}
if ($Distance -eq 0) {
    return $latest.ToString()
}
if ([version]$ProjectVersion -gt $latest) {
    $latest = [version]$ProjectVersion
    $Distance--
}
$patch = $latest.Build + $Distance
if ($patch -gt 65534) { throw 'The patch component exceeds the assembly version limit. Advance the project minor version.' }
return "$($latest.Major).$($latest.Minor).$patch"
