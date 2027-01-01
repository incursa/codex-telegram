param(
    [string] $Configuration = "Release",
    [string] $Runtime = "win-x64",
    [switch] $SkipPublish
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$solutionPath = Join-Path $repoRoot "CodexTelegram.slnx"
$testProjectPath = Join-Path $repoRoot "tests\Incursa.Codex.Telegram.Tests\Incursa.Codex.Telegram.Tests.csproj"
$publishOutput = Join-Path $repoRoot "artifacts\verify\release-readiness-$Runtime"

Push-Location $repoRoot
try {
    & (Join-Path $PSScriptRoot 'Test-ReleaseSource.ps1')
    & (Join-Path $PSScriptRoot 'Test-ReleaseVersion.ps1')
    dotnet build $solutionPath -c $Configuration -m:1
    if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE." }
    dotnet test $testProjectPath -c $Configuration --no-build --no-restore -m:1
    if ($LASTEXITCODE -ne 0) { throw "Tests failed with exit code $LASTEXITCODE." }
    & (Join-Path $repoRoot "scripts\Test-TelegramFuzzCorpus.ps1") -Configuration $Configuration -NoRestore -NoBuild
    dotnet format $solutionPath --verify-no-changes --no-restore --include `
        "src\Incursa.Codex.Telegram" `
        "src\Incursa.Codex.Telegram.Updater" `
        "tests\Incursa.Codex.Telegram.Tests"
    if ($LASTEXITCODE -ne 0) { throw "Formatting failed with exit code $LASTEXITCODE." }
    dotnet list $solutionPath package --vulnerable --include-transitive
    if ($LASTEXITCODE -ne 0) { throw "Package report failed with exit code $LASTEXITCODE." }
    & (Join-Path $repoRoot "scripts\Test-TrackedSecretScan.ps1")

    if (-not $SkipPublish) {
        if (Test-Path -LiteralPath $publishOutput) {
            Remove-Item -LiteralPath $publishOutput -Recurse -Force
        }

        & (Join-Path $repoRoot "scripts\Publish.ps1") -Runtime $Runtime -Configuration $Configuration -OutputDirectory $publishOutput

        if ($Runtime -eq "linux-x64") {
            & (Join-Path $repoRoot "scripts\Test-LinuxReleasePackaging.ps1") `
                -Configuration $Configuration `
                -PublishDirectory $publishOutput
        }
    }
}
finally {
    Pop-Location
}
