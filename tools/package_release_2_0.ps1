# package_release_2_0.ps1 - assemble the Racing Pedals 2.0.0 release kit.
# Inputs under OutDir (accepted binaries copied in without a rebuild; see the
# release-prep report for their provenance):
#   fw\    (--build-path firmware build: BIN/ELF/MAP + options)
#   apps\  (PedalsConfig.exe, Diagnostics.exe)
# Outputs under OutDir (default build\release_2_0_0\):
#   firmware_build_manifest.json, staging\<3 trees with internal SHA256SUMS.txt>,
#   archives\<3 zips>, SHA256SUMS.txt (archives), release_manifest.json/.md
# B-02a: the mandatory preflight gate (tools\preflash_check.ps1, release mode
# with the linked build manifest and -RequireExpectedSha) runs BEFORE anything
# is published. A rejected BIN (e.g. over the 63488-byte limit) aborts packaging
# with exit 1: no archive, no release manifest and no firmware manifest appear.
# Root EXEs are never touched by this script; user settings (curves-*.txt) are
# never included. Personal absolute paths (C:\Users\...) in shipped text files
# are refused. Outdated 1.2.5 screenshots are not packaged.
param(
  [string]$OutDir = '',
  [string]$FirmwareSource = '',
  [string]$PedalsConfigSource = '',
  [string]$DiagnosticsSource = ''
)
$ErrorActionPreference = 'Stop'
function Fail($m) { Write-Host "FAIL: $m"; exit 1 }
function Sha($p) { return (Get-FileHash $p -Algorithm SHA256).Hash.ToUpperInvariant() }
function Rel($base, $p) { return ($p.Substring($base.Length).TrimStart('\') -replace '\\','/') }

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (-not $OutDir) { $OutDir = Join-Path $repo 'build\release_2_0_0' }
$OutDir = [IO.Path]::GetFullPath($OutDir)
$fwDir = Join-Path $OutDir 'fw'
$appsDir = Join-Path $OutDir 'apps'
$stagingRoot = Join-Path $OutDir 'staging'
$archivesDir = Join-Path $OutDir 'archives'

$need = @(
  (Join-Path $fwDir 'pedals_stm32f103_hx711.ino.bin'),
  (Join-Path $fwDir 'pedals_stm32f103_hx711.ino.elf'),
  (Join-Path $fwDir 'pedals_stm32f103_hx711.ino.map'),
  (Join-Path $fwDir 'build.options.json'),
  (Join-Path $fwDir 'compile_commands.json'),
  (Join-Path $appsDir 'PedalsConfig.exe'),
  (Join-Path $appsDir 'Diagnostics.exe')
)
foreach ($f in $need) { if (-not (Test-Path $f)) { Fail "missing input: $f" } }

$sketchFiles = @('pedals_stm32f103_hx711.ino')
$sketchFiles += (Get-ChildItem (Join-Path $repo 'pedal_*.h') | ForEach-Object { $_.Name } | Sort-Object)
foreach ($n in $sketchFiles) { if (-not (Test-Path (Join-Path $repo $n))) { Fail "missing sketch source: $n" } }

# --- Linked firmware build manifest (BIN+MAP+ELF of one build) ---
$bin = Join-Path $fwDir 'pedals_stm32f103_hx711.ino.bin'
$map = Join-Path $fwDir 'pedals_stm32f103_hx711.ino.map'
$elf = Join-Path $fwDir 'pedals_stm32f103_hx711.ino.elf'
$fqbn = (Get-Content (Join-Path $fwDir 'build.options.json') -Raw | ConvertFrom-Json).fqbn
$manifest = [ordered]@{
  format = 'rp-firmware-build-manifest-v1'
  fqbn = $fqbn
  write_address = '0x08000000'
  bin_file = 'pedals_stm32f103_hx711.ino.bin'
  bin_size = (Get-Item $bin).Length
  bin_sha256 = Sha $bin
  map_file = 'pedals_stm32f103_hx711.ino.map'
  map_size = (Get-Item $map).Length
  map_sha256 = Sha $map
  elf_file = 'pedals_stm32f103_hx711.ino.elf'
  elf_size = (Get-Item $elf).Length
  elf_sha256 = Sha $elf
}
$manifestPath = Join-Path $OutDir 'firmware_build_manifest.json'

# --- B-02a: mandatory preflight BEFORE publishing anything -------------------
# Reuse the existing release gate as-is (no duplicated limit/address logic):
# exact FQBN, VECT_TAB_ADDR/.text, SP/Reset, BIN <= 63488, journal overlap,
# MAP<->BIN binding and linked BIN/MAP/ELF manifest hashes. The manifest used
# for the gate is a scratch copy in the temp folder; the real
# firmware_build_manifest.json is written only after the gate passes, so a
# rejected BIN leaves no archive and no manifest behind.
$preflight = Join-Path $repo 'tools\preflash_check.ps1'
if (-not (Test-Path $preflight)) { Fail "missing preflight gate: $preflight" }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$scratchManifest = Join-Path ([IO.Path]::GetTempPath()) ('rp_fw_manifest_' + [Guid]::NewGuid().ToString('N') + '.json')
$manifest | ConvertTo-Json | Set-Content -Encoding utf8 $scratchManifest
& powershell -ExecutionPolicy Bypass -File $preflight `
  -BuildDir $fwDir -WriteAddr 0x08000000 `
  -ExpectedSha $manifest.bin_sha256 -Manifest $scratchManifest -RequireExpectedSha
$preflightRc = $LASTEXITCODE
Remove-Item $scratchManifest -Force -ErrorAction SilentlyContinue
if ($preflightRc -ne 0) {
  Fail "preflight gate rejected the firmware BIN (exit $preflightRc): packaging aborted, nothing published (bin_size=$($manifest.bin_size), limit 63488)"
}
Write-Host "preflight gate: PASS (bin_size=$($manifest.bin_size) <= 63488)"

$manifest | ConvertTo-Json | Set-Content -Encoding utf8 $manifestPath
Write-Host "manifest: $manifestPath"

# --- Staging trees (clean recreate of staging/ only, guarded) ---
$outFull = [IO.Path]::GetFullPath($stagingRoot)
if (-not $outFull.StartsWith($OutDir)) { Fail "staging path escapes OutDir: $outFull" }
if (Test-Path $stagingRoot) { Remove-Item $stagingRoot -Recurse -Force }
$winTree = Join-Path $stagingRoot 'RacingPedals-2.0.0-windows'
$fwTree = Join-Path $stagingRoot 'RacingPedals-firmware-2.0.0'
$diagTree = Join-Path $stagingRoot 'RacingPedals-Diagnostics-1.0.0'
foreach ($t in @($winTree,$fwTree,$diagTree)) { New-Item -ItemType Directory -Force -Path $t | Out-Null }

function Copy-Into($src, $dstDir) {
  New-Item -ItemType Directory -Force -Path $dstDir | Out-Null
  Copy-Item $src (Join-Path $dstDir (Split-Path $src -Leaf)) -Force
}

# Windows tree
Copy-Into (Join-Path $appsDir 'PedalsConfig.exe') $winTree
Copy-Into (Join-Path $repo 'run.bat') $winTree
Copy-Into (Join-Path $repo 'README.md') $winTree
Copy-Into (Join-Path $repo 'README.ru.md') $winTree
Copy-Into (Join-Path $repo 'CHANGELOG.md') $winTree
Copy-Into (Join-Path $repo 'LICENSE') $winTree
Copy-Into (Join-Path $repo 'docs\UPDATE_AND_FLASH_2.0.en.md') (Join-Path $winTree 'docs')
Copy-Into (Join-Path $repo 'docs\UPDATE_AND_FLASH_2.0.ru.md') (Join-Path $winTree 'docs')
Copy-Into (Join-Path $repo 'docs\CONFIGURING_2.0.en.md') (Join-Path $winTree 'docs')
Copy-Into (Join-Path $repo 'docs\CONFIGURING_2.0.ru.md') (Join-Path $winTree 'docs')
Copy-Into (Join-Path $repo 'docs\DIAGNOSTICS_2.0.en.md') (Join-Path $winTree 'docs')
Copy-Into (Join-Path $repo 'docs\DIAGNOSTICS_2.0.ru.md') (Join-Path $winTree 'docs')
Copy-Into (Join-Path $repo 'docs\BUILDING_2.0.en.md') (Join-Path $winTree 'docs')
Copy-Into (Join-Path $repo 'docs\BUILDING_2.0.ru.md') (Join-Path $winTree 'docs')
Copy-Into (Join-Path $repo 'docs\DIAG_PROTOCOL_2.0.md') (Join-Path $winTree 'docs')
Copy-Into (Join-Path $repo 'docs\wiring-en.svg') (Join-Path $winTree 'docs')
Copy-Into (Join-Path $repo 'docs\wiring-ru.svg') (Join-Path $winTree 'docs')
Copy-Into (Join-Path $repo 'docs\RELEASE_NOTES_2.0.0.ru.md') (Join-Path $winTree 'docs')
Copy-Into (Join-Path $repo 'docs\RELEASE_NOTES_2.0.0.en.md') (Join-Path $winTree 'docs')
Copy-Into (Join-Path $repo 'docs\KNOWN_ISSUES_2.0.0.ru.md') (Join-Path $winTree 'docs')
Copy-Into (Join-Path $repo 'docs\KNOWN_ISSUES_2.0.0.en.md') (Join-Path $winTree 'docs')
# v2.0.0 screenshots referenced by README and guides (outdated v1.2.5 screenshots are NOT packaged)
foreach ($png in (Get-ChildItem (Join-Path $repo 'docs\screenshots\v2.0.0\*.png'))) {
  Copy-Into $png.FullName (Join-Path $winTree 'docs\screenshots\v2.0.0')
}

# Firmware tree (BIN+manifest+scripts+sketch+docs; ELF/MAP stay as kit evidence)
Copy-Into $bin (Join-Path $fwTree 'firmware')
Copy-Into $manifestPath $fwTree
Copy-Into (Join-Path $repo 'tools\preflash_check.ps1') (Join-Path $fwTree 'tools')
Copy-Into (Join-Path $repo 'tools\flash_with_check.ps1') (Join-Path $fwTree 'tools')
foreach ($n in $sketchFiles) { Copy-Into (Join-Path $repo $n) (Join-Path $fwTree 'sketch\pedals_stm32f103_hx711') }
Copy-Into (Join-Path $repo 'docs\UPDATE_AND_FLASH_2.0.en.md') (Join-Path $fwTree 'docs')
Copy-Into (Join-Path $repo 'docs\UPDATE_AND_FLASH_2.0.ru.md') (Join-Path $fwTree 'docs')
Copy-Into (Join-Path $repo 'docs\CONFIGURING_2.0.en.md') (Join-Path $fwTree 'docs')
Copy-Into (Join-Path $repo 'docs\CONFIGURING_2.0.ru.md') (Join-Path $fwTree 'docs')
Copy-Into (Join-Path $repo 'docs\KNOWN_ISSUES_2.0.0.en.md') (Join-Path $fwTree 'docs')
Copy-Into (Join-Path $repo 'docs\KNOWN_ISSUES_2.0.0.ru.md') (Join-Path $fwTree 'docs')
foreach ($png in (Get-ChildItem (Join-Path $repo 'docs\screenshots\v2.0.0\*.png'))) {
  Copy-Into $png.FullName (Join-Path $fwTree 'docs\screenshots\v2.0.0')
}

# Diagnostics tree
Copy-Into (Join-Path $appsDir 'Diagnostics.exe') $diagTree
Copy-Into (Join-Path $repo 'LICENSE') $diagTree
Copy-Into (Join-Path $repo 'docs\DIAGNOSTICS_2.0.en.md') (Join-Path $diagTree 'docs')
Copy-Into (Join-Path $repo 'docs\DIAGNOSTICS_2.0.ru.md') (Join-Path $diagTree 'docs')
Copy-Into (Join-Path $repo 'docs\DIAG_PROTOCOL_2.0.md') (Join-Path $diagTree 'docs')
Copy-Into (Join-Path $repo 'docs\UPDATE_AND_FLASH_2.0.en.md') (Join-Path $diagTree 'docs')
Copy-Into (Join-Path $repo 'docs\UPDATE_AND_FLASH_2.0.ru.md') (Join-Path $diagTree 'docs')
Copy-Into (Join-Path $repo 'docs\KNOWN_ISSUES_2.0.0.ru.md') (Join-Path $diagTree 'docs')
Copy-Into (Join-Path $repo 'docs\KNOWN_ISSUES_2.0.0.en.md') (Join-Path $diagTree 'docs')
Copy-Into (Join-Path $repo 'docs\RELEASE_NOTES_2.0.0.ru.md') (Join-Path $diagTree 'docs')
Copy-Into (Join-Path $repo 'docs\RELEASE_NOTES_2.0.0.en.md') (Join-Path $diagTree 'docs')
Copy-Into (Join-Path $repo 'docs\CONFIGURING_2.0.en.md') (Join-Path $diagTree 'docs')
Copy-Into (Join-Path $repo 'docs\CONFIGURING_2.0.ru.md') (Join-Path $diagTree 'docs')
foreach ($png in (Get-ChildItem (Join-Path $repo 'docs\screenshots\v2.0.0\*.png'))) {
  Copy-Into $png.FullName (Join-Path $diagTree 'docs\screenshots\v2.0.0')
}

# Refuse personal paths and user settings anywhere in staging.
$stagingFiles = Get-ChildItem $stagingRoot -Recurse -File
foreach ($f in $stagingFiles) {
  if ($f.Name -like 'curves*.txt') { Fail "user settings must not be packaged: $($f.FullName)" }
  if ($f.Extension -in @('.md','.ps1','.bat','.txt','.json','.ino','.h','.svg')) {
    $txt = Get-Content $f.FullName -Raw -ErrorAction SilentlyContinue
    if ($txt -match 'C:\\Users\\') { Fail "personal absolute path in shipped file: $($f.FullName)" }
  }
}

# Internal SHA256SUMS.txt per tree (lowercase, sha256sum format, sorted paths).
foreach ($t in @($winTree,$fwTree,$diagTree)) {
  $lines = @()
  Get-ChildItem $t -Recurse -File | Sort-Object FullName | ForEach-Object {
    $lines += ('{0}  {1}' -f (Sha $_.FullName).ToLowerInvariant(), (Rel $t $_.FullName))
  }
  $lines | Set-Content -Encoding ascii (Join-Path $t 'SHA256SUMS.txt')
}

# Archives: files at zip root, subfolders preserved.
New-Item -ItemType Directory -Force -Path $archivesDir | Out-Null
$trees = @(
  @{ Tree = $winTree; Zip = 'RacingPedals-2.0.0-windows.zip' },
  @{ Tree = $fwTree; Zip = 'RacingPedals-firmware-2.0.0.zip' },
  @{ Tree = $diagTree; Zip = 'RacingPedals-Diagnostics-1.0.0.zip' }
)
foreach ($e in $trees) {
  $zp = Join-Path $archivesDir $e.Zip
  if (Test-Path $zp) { Remove-Item $zp -Force }
  Compress-Archive -Path (Join-Path $e.Tree '*') -DestinationPath $zp
  Write-Host "archive: $zp ($((Get-Item $zp).Length) bytes, SHA256 $(Sha $zp))"
}

# Kit-level SHA256SUMS.txt for the three archives.
$sumLines = @()
foreach ($e in $trees) {
  $zp = Join-Path $archivesDir $e.Zip
  $sumLines += ('{0}  archives/{1}' -f (Sha $zp).ToLowerInvariant(), $e.Zip)
}
$sumLines | Set-Content -Encoding ascii (Join-Path $OutDir 'SHA256SUMS.txt')

# --- Release manifest: every kit artifact with full size + SHA-256 ---
$head = ''
try { $head = (& git -C $repo rev-parse HEAD 2>$null) } catch { $head = '' }
$packed = @()
$collectPaths = @()
$collectPaths += Get-ChildItem $stagingRoot -Recurse -File
$collectPaths += Get-ChildItem $archivesDir -File
$collectPaths += Get-Item $manifestPath
$collectPaths += Get-Item (Join-Path $OutDir 'SHA256SUMS.txt')
$collectPaths += Get-Item $bin
$collectPaths += Get-Item $map
$collectPaths += Get-Item $elf
$collectPaths | Sort-Object FullName | ForEach-Object {
  $packed += [ordered]@{ path = (Rel $OutDir $_.FullName); size = $_.Length; sha256 = (Sha $_.FullName) }
}
$cliVer = ''
try { $cliVer = (& arduino-cli version 2>$null | Select-Object -First 1) } catch { $cliVer = '' }
$cscPath = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$cscVer = ''
if (Test-Path $cscPath) { $cscVer = (Get-Item $cscPath).VersionInfo.FileVersion }
$releaseManifest = [ordered]@{
  format = 'rp-release-manifest-v1'
  stage = '2.0.0-final'
  status = 'FINAL'
  head = $head
  provenance = [ordered]@{
    note = 'Binaries are the accepted files copied into fw/ and apps/ without a rebuild; source descriptions are recorded by the caller.'
    firmware = $FirmwareSource
    pedalsconfig = $PedalsConfigSource
    diagnostics = $DiagnosticsSource
  }
  versions = [ordered]@{ firmware = '2.0.0'; pedalsconfig = '2.0.0'; diagnostics = '1.0.0'; protocol = '2.0.0' }
  toolchain = [ordered]@{
    arduino_cli = $cliVer; fqbn = $fqbn; stm32f1_core = '2022.9.26'
    usbcomposite = '0.99 (from core)'; csc_file_version = $cscVer
  }
  firmware_gate = [ordered]@{ bin_size = (Get-Item $bin).Length; bin_limit = 63488; load_address = '0x08000000'; journal_address = '0x0800F800' }
  artifacts = $packed
}
$relJson = Join-Path $OutDir 'release_manifest.json'
$releaseManifest | ConvertTo-Json -Depth 6 | Set-Content -Encoding utf8 $relJson

$md = @()
$md += '# Racing Pedals 2.0.0 - final release kit manifest'
$md += ''
$md += "- Stage: 2.0.0-final (v2.0.0 screenshots included in the repository; outdated v1.2.5 screenshots are not included)"
$md += "- Provenance: firmware=$FirmwareSource; PedalsConfig=$PedalsConfigSource; Diagnostics=$DiagnosticsSource (accepted binaries, copied without rebuild)"
$md += "- Preflight gate: PASS (mandatory, tools/preflash_check.ps1 release mode before packaging)"
$md += "- HEAD: $head"
$md += "- Firmware 2.0.0 BIN: $($manifest.bin_size) bytes (limit 63488), SHA-256 $($manifest.bin_sha256)"
$md += "- Archives SHA-256: see SHA256SUMS.txt (kit level) and per-archive paths below"
$md += ''
$md += '| Path | Size, bytes | SHA-256 |'
$md += '|---|---:|---|'
foreach ($a in $packed) { $md += "| $($a.path) | $($a.size) | $($a.sha256) |" }
$md | Set-Content -Encoding utf8 (Join-Path $OutDir 'release_manifest.md')

Write-Host "release manifest: $relJson"
Write-Host "PACKAGING OK"
exit 0
