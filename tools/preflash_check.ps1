# preflash_check.ps1 - MANDATORY step before every Flash write.
# EXIT 0 = PASS (may flash); EXIT 1 = FAIL (flashing BLOCKED).
# Analysis of a fresh local build (SHA printed as unconfirmed):
#   powershell -ExecutionPolicy Bypass -File tools\preflash_check.ps1 `
#     -BuildDir <your-build-folder>
# Release gate (trusted SHA + linked build manifest required):
#   powershell -ExecutionPolicy Bypass -File tools\preflash_check.ps1 `
#     -BuildDir <your-build-folder> -WriteAddr 0x08000000 `
#     -ExpectedSha <SHA256 of BIN from release manifest> `
#     -Manifest <firmware_build_manifest.json> -RequireExpectedSha
# Checks: exact release FQBN, VECT_TAB_ADDR, .text, SP/reset (and ELF entry when
# ELF is present), real end 0x08000000+BIN.Length without overflow and without
# overlap of the settings journal (last 2x1 KiB), BIN limit 63488 bytes,
# MAP end (_lm_rom_img_cfgp+4) == BIN end, BIN SHA and, when a manifest is
# given, BIN/MAP/ELF SHA and BIN size from that manifest.
param(
  [Parameter(Mandatory=$true)][string]$BuildDir,
  [string]$WriteAddr = '0x08000000',
  [string]$ExpectedSha = '',
  [string]$Manifest = '',
  [switch]$RequireExpectedSha
)

$ErrorActionPreference = 'Stop'
function Fail($msg) { Write-Host "FAIL: $msg"; exit 1 }

$ExpectedFqbn = 'stm32duino:STM32F1:genericSTM32F103C:device_variant=STM32F103C8,upload_method=STLinkMethod,cpu_speed=speed_72mhz,opt=osstd'
$JournalAddr = [uint64]0x0800F800
$MaxBinBytes = 63488

# Arbitrary write addresses are prohibited: the candidate loads only at 0x08000000.
$write64 = 0
try { $write64 = [Convert]::ToUInt64($WriteAddr, 16) } catch { Fail "WriteAddr '$WriteAddr' does not parse as hex" }
if ($write64 -ne [uint64]0x08000000) { Fail "WriteAddr=0x$('{0:X}' -f $write64) prohibited: flashing is allowed only at 0x08000000" }
$write = [uint32]$write64

if ($ExpectedSha -and $ExpectedSha -notmatch '^[0-9A-Fa-f]{64}$') { Fail "ExpectedSha must be a SHA-256 (64 hex chars)" }
if ($RequireExpectedSha -and -not $ExpectedSha) { Fail "-RequireExpectedSha given but ExpectedSha is empty: release gate requires a trusted BIN SHA" }

$bin = Join-Path $BuildDir 'pedals_stm32f103_hx711.ino.bin'
$map = Join-Path $BuildDir 'pedals_stm32f103_hx711.ino.map'
$elf = Join-Path $BuildDir 'pedals_stm32f103_hx711.ino.elf'
$cc  = Join-Path $BuildDir 'compile_commands.json'
$bo  = Join-Path $BuildDir 'build.options.json'

foreach ($f in @($bin,$map,$cc,$bo)) { if (-not (Test-Path $f)) { Fail "missing $f" } }

# 1) FQBN: exact match with the fixed release toolchain.
$fqbn = (Get-Content $bo -Raw | ConvertFrom-Json).fqbn
if ($fqbn -ne $ExpectedFqbn) { Fail "FQBN mismatch.`n  actual:   $fqbn`n  expected: $ExpectedFqbn" }

# 2) VECT_TAB_ADDR
$ccRaw = Get-Content $cc -Raw
$m = [regex]::Match($ccRaw, '-DVECT_TAB_ADDR=0x([0-9A-Fa-f]+)')
if (-not $m.Success) { Fail "VECT_TAB_ADDR not found" }
$vect = [Convert]::ToUInt32($m.Groups[1].Value, 16)
if ($vect -ne $write) { Fail "VECT_TAB_ADDR=0x$('{0:X}' -f $vect) != write 0x$('{0:X}' -f $write)" }

# 3) .text / vector table address
$mapRaw = Get-Content $map -Raw
$mt = [regex]::Match($mapRaw, '(?m)^\.text\s+0x([0-9A-Fa-f]+)')
if (-not $mt.Success) { Fail ".text address not found" }
$text = [Convert]::ToUInt32($mt.Groups[1].Value, 16)
if ($text -ne $write) { Fail ".text=0x$('{0:X}' -f $text) != write 0x$('{0:X}' -f $write)" }

# 4) BIN: real end, 63488 limit, journal, SP/reset, MAP<->BIN binding
$bytesLen = (Get-Item $bin).Length
if ($bytesLen -lt 8) { Fail "bin too small ($bytesLen)" }
if ($bytesLen -gt $MaxBinBytes) { Fail "BIN.Length=$bytesLen exceeds limit $MaxBinBytes (last 2x1 KiB is the settings journal)" }
$binEnd64 = [uint64]$write + [uint64]$bytesLen
if ($binEnd64 -gt [uint64]4294967295) { Fail "image end 0x$('{0:X}' -f $binEnd64) overflows 32-bit address space" }
if ($binEnd64 -gt $JournalAddr) { Fail "BIN end 0x$('{0:X}' -f $binEnd64) overlaps journal at 0x$('{0:X}' -f $JournalAddr)" }

$me = [regex]::Match($mapRaw, '0x([0-9A-Fa-f]+)\s+_lm_rom_img_cfgp')
if (-not $me.Success) { Fail "_lm_rom_img_cfgp not found" }
$imgEnd64 = [uint64][Convert]::ToUInt32($me.Groups[1].Value, 16) + 4
if ($imgEnd64 -gt $JournalAddr) { Fail "image end (MAP) 0x$('{0:X}' -f $imgEnd64) overlaps journal 0x$('{0:X}' -f $JournalAddr)" }
if ($imgEnd64 -ne $binEnd64) { Fail "MAP/BIN mismatch: MAP end 0x$('{0:X}' -f $imgEnd64) != BIN end 0x$('{0:X}' -f $binEnd64) (MAP from another build or BIN changed)" }

$bytes = [System.IO.File]::ReadAllBytes($bin)
$sp = [BitConverter]::ToUInt32($bytes, 0)
$pc = [BitConverter]::ToUInt32($bytes, 4)
$ramBase = 0x20000000; $ramSize = 20480
if ($sp -lt $ramBase -or $sp -gt ($ramBase + $ramSize)) { Fail "initial SP=0x$('{0:X}' -f $sp) outside RAM" }
if ($pc -lt $text -or $pc -ge $imgEnd64) { Fail "Reset PC=0x$('{0:X}' -f $pc) outside .text" }

# 5) ELF (when present): ELF32 signature and e_entry == Reset PC from BIN.
$elfNote = 'ELF absent (not checked)'
if (Test-Path $elf) {
  $eb = [System.IO.File]::ReadAllBytes($elf)
  if ($eb.Length -lt 52 -or $eb[0] -ne 0x7F -or $eb[1] -ne 0x45 -or $eb[2] -ne 0x4C -or $eb[3] -ne 0x46) { Fail "ELF corrupt (missing ELF signature)" }
  $entry = [BitConverter]::ToUInt32($eb, 24)
  if ($entry -ne $pc) { Fail "ELF entry=0x$('{0:X}' -f $entry) != Reset PC=0x$('{0:X}' -f $pc) (BIN/ELF from different builds)" }
  $elfNote = "ELF entry=0x$('{0:X}' -f $entry) == Reset PC"
}

# 6) BIN SHA and linked build manifest (BIN+MAP+ELF of one build).
$sha = (Get-FileHash $bin -Algorithm SHA256).Hash.ToUpperInvariant()
$shaStatus = 'UNCONFIRMED (local-build analysis; no ExpectedSha given - NOT for flashing)'
if ($ExpectedSha) {
  if ($sha -ne $ExpectedSha.ToUpperInvariant()) { Fail "SHA256 mismatch: actual $sha != expected $($ExpectedSha.ToUpperInvariant())" }
  $shaStatus = 'CONFIRMED (-ExpectedSha matched)'
}

$manifestStatus = 'no manifest given'
if ($Manifest) {
  if (-not (Test-Path $Manifest)) { Fail "missing manifest $Manifest" }
  $man = $null
  try { $man = Get-Content $Manifest -Raw | ConvertFrom-Json } catch { Fail "manifest $Manifest is not valid JSON: $($_.Exception.Message)" }
  if ($man.format -and $man.format -ne 'rp-firmware-build-manifest-v1') { Fail "manifest format '$($man.format)' unsupported (expected rp-firmware-build-manifest-v1)" }
  if ($man.fqbn -and $man.fqbn -ne $ExpectedFqbn) { Fail "manifest FQBN mismatch" }
  if ($man.write_address -and $man.write_address -ne '0x08000000') { Fail "manifest write_address='$($man.write_address)' prohibited" }
  $binSha = $man.bin_sha256
  if (-not $binSha) { Fail "manifest has no bin_sha256" }
  if ($binSha.ToUpperInvariant() -ne $sha) { Fail "manifest BIN SHA mismatch: actual $sha != manifest $($binSha.ToUpperInvariant())" }
  if ($man.bin_size -and [int64]$man.bin_size -ne [int64]$bytesLen) { Fail "manifest BIN size mismatch: actual $bytesLen != manifest $($man.bin_size)" }
  $mapSha = $man.map_sha256
  if (-not $mapSha) { Fail "manifest has no map_sha256" }
  $mapHash = (Get-FileHash $map -Algorithm SHA256).Hash.ToUpperInvariant()
  if ($mapSha.ToUpperInvariant() -ne $mapHash) { Fail "manifest MAP SHA mismatch: actual $mapHash != manifest $($mapSha.ToUpperInvariant()) (MAP from another build or substituted)" }
  if ($man.elf_sha256) {
    if (-not (Test-Path $elf)) { Fail "manifest requires ELF but $elf is missing" }
    $elfHash = (Get-FileHash $elf -Algorithm SHA256).Hash.ToUpperInvariant()
    if ($man.elf_sha256.ToUpperInvariant() -ne $elfHash) { Fail "manifest ELF SHA mismatch: actual $elfHash != manifest $($man.elf_sha256.ToUpperInvariant())" }
  }
  $elfPart = ''
  if ($man.elf_sha256) { $elfPart = '/ELF' }
  $manifestStatus = "manifest OK ($Manifest): BIN/MAP$elfPart hashes and BIN size match"
}

Write-Host "PASS: build=$BuildDir"
Write-Host "  FQBN=$fqbn"
Write-Host "  VECT_TAB_ADDR=0x$('{0:X}' -f $vect)  .text=0x$('{0:X}' -f $text)  write=0x$('{0:X}' -f $write)"
Write-Host "  image_end=0x$('{0:X}' -f $imgEnd64) == BIN end 0x$('{0:X}' -f $binEnd64) <= journal=0x$('{0:X}' -f $JournalAddr); BIN.Length=$bytesLen <= $MaxBinBytes"
Write-Host "  SP=0x$('{0:X}' -f $sp)  ResetPC=0x$('{0:X}' -f $pc)  $elfNote"
Write-Host "  SHA256=$sha  [$shaStatus]"
Write-Host "  $manifestStatus"
exit 0
