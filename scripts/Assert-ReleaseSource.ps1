param(
    [hashtable] $Source = @{
        eventName = $env:GITHUB_EVENT_NAME
        repository = $env:GITHUB_REPOSITORY
        repositoryId = $env:GITHUB_REPOSITORY_ID
        owner = $env:GITHUB_REPOSITORY_OWNER
        ownerId = $env:GITHUB_REPOSITORY_OWNER_ID
        ref = $env:GITHUB_REF
        protected = $env:GITHUB_REF_PROTECTED
        runId = $env:GITHUB_RUN_ID
        attempt = $env:GITHUB_RUN_ATTEMPT
        commit = $env:GITHUB_SHA
        workflow = $env:GITHUB_WORKFLOW_REF
        workflowCommit = $env:GITHUB_WORKFLOW_SHA
        payload = Get-Content -LiteralPath $env:GITHUB_EVENT_PATH -Raw | ConvertFrom-Json -AsHashtable
    }
)

$ErrorActionPreference = 'Stop'
$repository = 'incursa/codex-telegram'
$ref = 'refs/heads/main'
$eventRepository = $Source.payload.repository

if ($Source.eventName -cne 'push' -or $Source.ref -cne $ref -or $Source.payload.ref -cne $ref -or
    $Source.protected -ine 'true' -or $Source.attempt -cne '1' -or $Source.runId -cnotmatch '^[1-9][0-9]*$' -or
    $Source.commit -cnotmatch '^[0-9a-f]{40}$' -or $Source.payload.after -cne $Source.commit -or
    $Source.workflow -cne "$repository/.github/workflows/publish.yml@$ref" -or $Source.workflowCommit -cne $Source.commit -or
    $Source.payload.deleted -isnot [bool] -or $Source.payload.deleted) {
    throw 'Release requests require the original workflow and the first push run on protected main.'
}

if ($Source.repository -cne $repository -or $Source.repositoryId -cne '1227759639' -or $Source.owner -cne 'incursa' -or $Source.ownerId -cne '248544364' -or
    $eventRepository.full_name -cne $repository -or $eventRepository.id -ne 1227759639 -or $eventRepository.owner.id -ne 248544364 -or
    $eventRepository.default_branch -cne 'main' -or $eventRepository.visibility -cne 'public' -or
    $eventRepository.private -isnot [bool] -or $eventRepository.private -or
    $eventRepository.fork -isnot [bool] -or $eventRepository.fork) {
    throw 'Release requests require the original public repository.'
}
