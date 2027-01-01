param(
    [Parameter(Mandatory)] [string] $InventoryPath,
    [Parameter(Mandatory)] [string] $InventorySha256,
    [Parameter(Mandatory)] [string] $WindowsDirectory,
    [Parameter(Mandatory)] [string] $OutputDirectory,
    [Parameter(Mandatory)] [string] $Version
)

$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'Assert-ReleaseSource.ps1')

if ($InventorySha256 -cnotmatch '^[0-9a-f]{64}$' -or
    (Get-FileHash -LiteralPath $InventoryPath -Algorithm SHA256).Hash -ine $InventorySha256) {
    throw 'The downloaded release inventory differs from the verified inventory.'
}

$inventory = Get-Content -LiteralPath $InventoryPath -Raw | ConvertFrom-Json -AsHashtable
if ($inventory.repository -cne $env:GITHUB_REPOSITORY -or $inventory.ref -cne $env:GITHUB_REF -or
    $inventory.commit -cne $env:GITHUB_SHA -or $inventory.runId -cne $env:GITHUB_RUN_ID -or
    $inventory.runAttempt -cne $env:GITHUB_RUN_ATTEMPT -or $inventory.version -cne $Version -or
    $Version -cnotmatch '^(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2}$' -or $inventory.assets.Count -ne 11) {
    throw 'The release inventory must match this source, run, first attempt and version.'
}

$name = 'codex-telegram-win-x64.exe'
$entry = @($inventory.assets | Where-Object { $_.name -ceq $name })
if ($entry.Count -ne 1 -or $entry[0].sha256 -cnotmatch '^[0-9a-f]{64}$') {
    throw 'Expected one Windows executable in the verified inventory.'
}

$source = Join-Path $WindowsDirectory $name
if ((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ine $entry[0].sha256) {
    throw 'The Windows executable differs from the verified inventory.'
}
$stream = [IO.File]::OpenRead($source)
try {
    $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
    try {
        $headers = $pe.PEHeaders
        $certificate = $headers.PEHeader.CertificateTableDirectory
        if (!$headers.IsExe -or $headers.CoffHeader.Machine -ne 'Amd64' -or
            $certificate.Size -ne 0 -or $certificate.RelativeVirtualAddress -ne 0) {
            throw 'Expected an unsigned Windows x64 executable.'
        }
    }
    finally { $pe.Dispose() }
}
finally { $stream.Dispose() }

New-Item -ItemType Directory -Path $OutputDirectory | Out-Null
$destination = Join-Path $OutputDirectory $name
Copy-Item -LiteralPath $source -Destination $destination
$digest = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash.ToLowerInvariant()
if ($digest -cne $entry[0].sha256) { throw 'Staged executable digest changed.' }

[ordered]@{
    schemaVersion = 1
    artifactKind = 'windows-authenticode-files'
    sourceRepository = $env:GITHUB_REPOSITORY
    sourceCommitSha = $env:GITHUB_SHA
    releaseVersion = $Version
    createdAt = [DateTime]::UtcNow.ToString('o')
    artifacts = @([ordered]@{ file = $name; sha256 = $digest; metadata = @{ fileType = 'exe' } })
    artifactMetadata = @{}
    evidence = @()
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'release-manifest.json') -Encoding utf8NoBOM
