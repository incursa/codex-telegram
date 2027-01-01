$ErrorActionPreference = 'Stop'
$guard = Join-Path $PSScriptRoot 'Assert-ReleaseSource.ps1'
$commit = 'a' * 40
$source = @{
    eventName = 'push'
    repository = 'incursa/codex-telegram'
    repositoryId = '1227759639'
    owner = 'incursa'
    ownerId = '248544364'
    ref = 'refs/heads/main'
    protected = 'true'
    runId = '123'
    attempt = '1'
    commit = $commit
    workflow = 'incursa/codex-telegram/.github/workflows/publish.yml@refs/heads/main'
    workflowCommit = $commit
    payload = @{
        ref = 'refs/heads/main'
        after = $commit
        deleted = $false
        repository = @{
            id = 1227759639
            full_name = 'incursa/codex-telegram'
            owner = @{ id = 248544364 }
            default_branch = 'main'
            visibility = 'public'
            private = $false
            fork = $false
        }
    }
}
& $guard -Source $source
$cases = @(
    @{ eventName = 'pull_request' },
    @{ eventName = 'pull_request_target' },
    @{ eventName = 'workflow_dispatch' },
    @{ repository = 'another-owner/codex-telegram' },
    @{ repositoryId = '123' },
    @{ ownerId = '321' },
    @{ owner = 'another-owner' },
    @{ ref = 'refs/tags/v1.0.0' },
    @{ protected = 'false' },
    @{ attempt = '2' },
    @{ workflow = 'incursa/codex-telegram/.github/workflows/ci.yml@refs/heads/main' },
    @{ workflowCommit = ('b' * 40) },
    @{ 'payload.after' = ('b' * 40) },
    @{ 'payload.deleted' = $true },
    @{ 'payload.repository.fork' = $true },
    @{ 'payload.repository.fork' = $null },
    @{ 'payload.repository.private' = $true },
    @{ 'payload.repository.visibility' = 'private' },
    @{ 'payload.repository.id' = 123 },
    @{ 'payload.repository.owner.id' = 321 }
)
foreach ($case in $cases) {
    $copy = $source | ConvertTo-Json -Depth 5 | ConvertFrom-Json -AsHashtable
    $key = @($case.Keys)[0]
    $node = $copy
    $terms = $key.Split('.')
    for ($i = 0; $i -lt $terms.Length - 1; $i++) { $node = $node[$terms[$i]] }
    $node[$terms[-1]] = $case[$key]
    try { & $guard -Source $copy }
    catch {
        if ($_.Exception.Message -notlike 'Release requests require*') { throw }
        continue
    }
    throw "Accepted an invalid release source ($key)."
}
Write-Host "Accepted the protected source and rejected $($cases.Count) ineligible release requests."
