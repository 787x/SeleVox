#requires -Version 7.2
param([Parameter(Mandatory)][string]$FixtureDirectory,
    [string]$ResultsDirectory = (Join-Path $PSScriptRoot '../TestResults/ci'))
$ErrorActionPreference = 'Stop'
$oldFixture = $env:SELEVOX_OCR_WORKER_FIXTURE
$env:SELEVOX_OCR_WORKER_FIXTURE = (Resolve-Path -LiteralPath (Join-Path $FixtureDirectory 'selevox_ocr_worker.exe')).Path
try {
    dotnet test (Join-Path $PSScriptRoot '../tests/SeleVox.Tests') -c Release --no-build --no-restore `
        --filter 'Category=OcrWorker' --results-directory $ResultsDirectory --logger 'trx;LogFileName=ocr-worker.trx' --blame-hang-timeout 1m
    if ($LASTEXITCODE -ne 0) { throw "OCR Worker integration tests failed (exit $LASTEXITCODE)" }
} finally { $env:SELEVOX_OCR_WORKER_FIXTURE = $oldFixture }
