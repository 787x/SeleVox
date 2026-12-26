# Copy only the native outputs needed for packaging, ABI checks and Worker tests.
param(
    [Parameter(Mandatory)][string]$Build,
    [Parameter(Mandatory)][string]$Cache,
    [switch]$Restore
)
$ErrorActionPreference = 'Stop'
$outputs = @(
    'bin/selevox_ocr.dll', 'bin/selevox_ocr_worker.exe', 'bin/selevox_ocr_test.exe',
    'worker-fixture/selevox_ocr.dll', 'worker-fixture/selevox_ocr_worker.exe'
)
$manifest = Join-Path $Cache 'hashes.json'
$hashes = @{}
if ($Restore) {
    $hashes = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json -AsHashtable
}
foreach ($relative in $outputs) {
    $source = Join-Path $Build $relative
    $target = Join-Path $Cache $relative
    if ($Restore) { $source, $target = $target, $source }
    $hash = (Get-FileHash -LiteralPath $source).Hash
    if ($Restore -and $hash -ne $hashes[$relative]) { throw "Invalid cached file $relative" }
    $hashes[$relative] = $hash
    New-Item -ItemType Directory -Force -Path (Split-Path $target) | Out-Null
    Copy-Item -LiteralPath $source -Destination $target
}
if (!$Restore) { $hashes | ConvertTo-Json | Set-Content -LiteralPath $manifest }
