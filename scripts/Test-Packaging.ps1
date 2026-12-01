#requires -Version 7.2
param([string]$VersionTag = 'v0.0.0-rc.1', [string]$PublishDirectory = (Join-Path $PSScriptRoot '..\artifacts\win-x64'), [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts\release'))
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Release-Version.ps1')
function Expect-Failure([scriptblock]$Action, [string]$Pattern) {
    $failure = $null
    try { & $Action } catch { $failure = $_ }
    if (-not $failure -or $failure.Exception.Message -notmatch $Pattern) { throw "Expected rejection: $Pattern" }
    Write-Host "Expected rejection passed: $Pattern"
}
$version = Get-ReleaseVersion $VersionTag
foreach ($tag in @('v01.2.3', '1.2.3', 'v1.2', 'v1.2.3-rc.0', 'v1.2.3-rc.01', 'v1.2.3-beta.1', "v1.2.3`n", 'v65535.0.0')) {
    Expect-Failure { Get-ReleaseVersion $tag } 'Invalid version|assembly limit'
}
$stable = Get-ReleaseVersion 'v12.34.56'
if ($stable.Prerelease -or $stable.ZipName -cne 'SeleVox-v12.34.56-win-x64-portable.zip' -or $stable.Numeric -ne '12.34.56.0') { throw 'Stable version mapping failed' }
$ocr = Join-Path $PublishDirectory 'OcrCuda'
$native = Join-Path (Resolve-Path -LiteralPath $ocr).Path 'selevox_ocr.dll'
$dependency = Join-Path $ocr 'cublasLt64_13.dll'
$fallback = Join-Path (Split-Path ([IO.Path]::GetFullPath($PublishDirectory))) ('ocr-path-' + [guid]::NewGuid())
New-Item -ItemType Directory -Path $fallback | Out-Null
$backup = Join-Path $fallback 'cublasLt64_13.dll'
$originalPath = $env:Path
try {
    Move-Item -LiteralPath $dependency -Destination $backup
    $env:Path = "$fallback;$originalPath"
    & (Join-Path $PSScriptRoot 'Test-OcrCudaWorker.ps1') -Directory $ocr -ExpectRuntimeError
    Expect-Failure { & (Join-Path $PSScriptRoot 'Test-Publish.ps1') -PublishDirectory $PublishDirectory } 'Missing or empty OCR runtime file'
} finally {
    $env:Path = $originalPath
    if (Test-Path -LiteralPath $backup) { Move-Item -LiteralPath $backup -Destination $dependency }
    Remove-Item -LiteralPath $fallback
}
& (Join-Path $PSScriptRoot 'Test-OcrCudaWorker.ps1') -Directory $ocr
$originalNative = [IO.File]::ReadAllBytes($native)
$changed = [byte[]]$originalNative.Clone()
try {
    $changed[$changed.Length - 1] = $changed[$changed.Length - 1] -bxor 1
    [IO.File]::WriteAllBytes($native, $changed)
    Expect-Failure { & (Join-Path $PSScriptRoot 'Test-OcrCudaRelease.ps1') -Directory $ocr } 'SHA-256 mismatch'
    $machine = [BitConverter]::ToInt32($changed, 0x3C) + 4
    $changed[$machine] = 0x4C
    $changed[$machine + 1] = 0x01
    [IO.File]::WriteAllBytes($native, $changed)
    Expect-Failure { & (Join-Path $PSScriptRoot 'Test-OcrCudaRelease.ps1') -Directory $ocr } 'not x64'
} finally { [IO.File]::WriteAllBytes($native, $originalNative) }
$worker = Join-Path $ocr 'selevox_ocr_worker.exe'
$originalWorker = [IO.File]::ReadAllBytes($worker)
try {
    [IO.File]::Delete($worker)
    Expect-Failure { & (Join-Path $PSScriptRoot 'Test-OcrCudaRelease.ps1') -Directory $ocr } 'Missing or empty OCR runtime file'
    $changedWorker = [byte[]]$originalWorker.Clone()
    $changedWorker[-1] = $changedWorker[-1] -bxor 1
    [IO.File]::WriteAllBytes($worker, $changedWorker)
    Expect-Failure { & (Join-Path $PSScriptRoot 'Test-OcrCudaRelease.ps1') -Directory $ocr } 'SHA-256 mismatch'
    $machine = [BitConverter]::ToInt32($changedWorker, 0x3C) + 4
    $changedWorker[$machine] = 0x4C
    $changedWorker[$machine + 1] = 0x01
    [IO.File]::WriteAllBytes($worker, $changedWorker)
    Expect-Failure { & (Join-Path $PSScriptRoot 'Test-OcrCudaRelease.ps1') -Directory $ocr } 'not x64'
} finally { [IO.File]::WriteAllBytes($worker, $originalWorker) }
$manifest = Join-Path $ocr 'runtime.json'
$originalManifest = [IO.File]::ReadAllText($manifest)
try {
    [IO.File]::WriteAllText($manifest, $originalManifest.Replace('"13.4.1"', '"13.4.2"'))
    Expect-Failure { & (Join-Path $PSScriptRoot 'Test-OcrCudaRelease.ps1') -Directory $ocr } 'version mismatch'
    [IO.File]::WriteAllText($manifest, ($originalManifest -replace '("workerProtocol"\s*:\s*)1', '${1}2'))
    Expect-Failure { & (Join-Path $PSScriptRoot 'Test-OcrCudaRelease.ps1') -Directory $ocr } 'version mismatch'
} finally { [IO.File]::WriteAllText($manifest, $originalManifest) }
$forbidden = Join-Path $PublishDirectory ('test-' + [guid]::NewGuid() + '.GGUF')
try {
    [IO.File]::WriteAllText($forbidden, 'Exclusion test marker')
    Expect-Failure { & (Join-Path $PSScriptRoot 'Test-Publish.ps1') -PublishDirectory $PublishDirectory } 'forbidden'
} finally { Remove-Item -LiteralPath $forbidden }
& (Join-Path $PSScriptRoot 'Package-Windows.ps1') -VersionTag $VersionTag -PublishDirectory $PublishDirectory -OutputDirectory $OutputDirectory
& (Join-Path $PSScriptRoot 'Test-ReleaseAssets.ps1') -Directory $OutputDirectory -VersionTag $VersionTag
$zip = Join-Path $OutputDirectory $version.ZipName
$sum = Join-Path $OutputDirectory 'SHA256SUMS.txt'
$originalSum = [IO.File]::ReadAllText($sum)
try {
    [IO.File]::WriteAllText($sum, ('0' * 64) + "  $($version.ZipName)`n")
    Expect-Failure { & (Join-Path $PSScriptRoot 'Test-ReleaseAssets.ps1') -Directory $OutputDirectory -VersionTag $VersionTag } 'SHA256SUMS'
} finally { [IO.File]::WriteAllText($sum, $originalSum, [Text.UTF8Encoding]::new($false)) }
$setup = Join-Path $OutputDirectory $version.SetupName
$hidden = "$setup.missing"
try {
    Move-Item -LiteralPath $setup -Destination $hidden
    Expect-Failure { & (Join-Path $PSScriptRoot 'Test-ReleaseAssets.ps1') -Directory $OutputDirectory -VersionTag $VersionTag } 'Expected exactly'
} finally { Move-Item -LiteralPath $hidden -Destination $setup }
Expect-Failure { & (Join-Path $PSScriptRoot 'Test-Installer.ps1') -SetupPath $setup -VersionTag 'v9.9.9' } 'version mismatch'
function Toggle-LastByte([string]$Path) {
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite)
    try {
        $stream.Position = $stream.Length - 1
        $lastByte = $stream.ReadByte()
        $stream.Position--
        $stream.WriteByte([byte]($lastByte -bxor 1))
    } finally { $stream.Dispose() }
}
Toggle-LastByte $setup
try {
    Expect-Failure { & (Join-Path $PSScriptRoot 'Test-ReleaseAssets.ps1') -Directory $OutputDirectory -VersionTag $VersionTag } 'SHA256SUMS'
} finally { Toggle-LastByte $setup }
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('SeleVox-package-test-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $scratch | Out-Null
try {
    $badZip = Join-Path $scratch $version.ZipName
    $archive = [IO.Compression.ZipFile]::Open($badZip, [IO.Compression.ZipArchiveMode]::Create)
    try { $null = $archive.CreateEntry('unexpected/file.txt') } finally { $archive.Dispose() }
    Expect-Failure { & (Join-Path $PSScriptRoot 'Test-Portable.ps1') -ZipPath $badZip -PublishDirectory $PublishDirectory -VersionTag $VersionTag } 'unexpected ZIP entry'
    Copy-Item -LiteralPath $zip -Destination $badZip -Force
    $archive = [IO.Compression.ZipFile]::Open($badZip, [IO.Compression.ZipArchiveMode]::Update)
    try {
        $entry = $archive.GetEntry('SeleVox/OcrData/eng.traineddata'); $entry.Delete()
    } finally { $archive.Dispose() }
    Expect-Failure { & (Join-Path $PSScriptRoot 'Test-Portable.ps1') -ZipPath $badZip -PublishDirectory $PublishDirectory -VersionTag $VersionTag } 'file count'
    Copy-Item -LiteralPath $zip -Destination $badZip -Force
    $archive = [IO.Compression.ZipFile]::Open($badZip, [IO.Compression.ZipArchiveMode]::Update)
    try {
        $entry = $archive.GetEntry('SeleVox/SeleVox.Core.dll'); $entry.Delete()
        $stream = $archive.CreateEntry('SeleVox/SeleVox.Core.dll').Open()
        try { $stream.WriteByte(0) } finally { $stream.Dispose() }
    } finally { $archive.Dispose() }
    Expect-Failure { & (Join-Path $PSScriptRoot 'Test-Portable.ps1') -ZipPath $badZip -PublishDirectory $PublishDirectory -VersionTag $VersionTag } 'path/hash mismatch'
    Expect-Failure { Assert-PublishVersion $PublishDirectory (Get-ReleaseVersion 'v9.9.9') } 'version mismatch'
} finally {
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
    if (-not [IO.Path]::GetFullPath($scratch).StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe package test cleanup path' }
    Remove-Item -LiteralPath $scratch -Recurse -Force
}
& (Join-Path $PSScriptRoot 'Test-ReleaseAssets.ps1') -Directory $OutputDirectory -VersionTag $VersionTag
