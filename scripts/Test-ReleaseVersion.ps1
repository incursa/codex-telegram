$ErrorActionPreference = 'Stop'
$resolve = Join-Path $PSScriptRoot 'Get-ReleaseVersion.ps1'
$main = 'refs/heads/main'
$tags = @('v1.0.9', 'v1.0.61', 'v2.0.0-rc.1', 'vNext', 'v01.3.5')
$cases = @(
    @($main, '1.0.61', 1, '1.0.62'),
    @($main, '1.0.61', 2, '1.0.63'),
    @($main, '1.0.61', 0, '1.0.61'),
    @($main, '2.0.0', 1, '2.0.0'),
    @('refs/tags/v1.0.60', '1.0.61', 0, '1.0.60'),
    @('refs/tags/v2.0.0-rc.1', '1.0.61', 0, '2.0.0-rc.1'),
    @('refs/heads/review', '1.0.61', 2, '1.0.61')
)
foreach ($case in $cases) {
    $actual = & $resolve -SourceRef $case[0] -ProjectVersion $case[1] -MergedTags $tags -Distance $case[2]
    if ($actual -cne $case[3]) { throw "Expected $($case[3]) for $($case[0]), got $actual." }
}
if ((& $resolve -SourceRef $main -ProjectVersion '1.0.0' -MergedTags @()) -cne '1.0.0') {
    throw 'The first candidate must use the project version.'
}
foreach ($ref in 'refs/tags/vnext', 'refs/tags/v1.2', 'refs/tags/v1.2.3-') {
    try { & $resolve -SourceRef $ref | Out-Null }
    catch { continue }
    throw "Unexpectedly accepted $ref."
}
Write-Host 'Release version checks passed.'
