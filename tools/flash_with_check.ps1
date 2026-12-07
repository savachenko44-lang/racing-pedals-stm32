# flash_with_check.ps1 - mandatory preflight gate before flashing.
# Default is DRY-RUN (no flashing): preflight runs on one isolated staging copy.
# Real flashing only with -DoFlash, a mandatory trusted -ExpectedSha, and a
# ST-LINK_CLI found without personal absolute paths (explicit -StLinkCli wins,
# otherwise the fixed 2022.9.26 stm32duino install under Arduino15).
# Arbitrary write addresses are prohibited: only 0x08000000; erase covers
# pages 0..61 only, journal pages 62..63 are never included in erase.
# Dry-run analysis:
#   powershell -ExecutionPolicy Bypass -File tools\flash_with_check.ps1 `
#     -BuildDir <your-build-folder>
# Release gate (flashing a real controller requires separate explicit permission):
#   powershell -ExecutionPolicy Bypass -File tools\flash_with_check.ps1 `
#     -BuildDir <your-build-folder> -ExpectedSha <SHA256 of BIN> `
#     -Manifest <firmware_build_manifest.json> -DoFlash
param(
  [Parameter(Mandatory=$true)][string]$BuildDir,
  [string]$WriteAddr = '0x08000000',
  [string]$ExpectedSha = '',
  [string]$Manifest = '',
  [Alias('Cli')][string]$StLinkCli = '',
  [switch]$DoFlash
)

$ErrorActionPreference = 'Stop'
function Blocked($msg) { Write-Host "BLOCKED: $msg"; exit 1 }

if ($WriteAddr -ne '0x08000000') { Blocked "WriteAddr='$WriteAddr' prohibited: flashing is allowed only at 0x08000000" }

$check = Join-Path $PSScriptRoot 'preflash_check.ps1'
if (-not (Test-Path $check)) { Blocked "preflash_check.ps1 not found next to this script: $check" }
if (-not (Test-Path $BuildDir)) { Blocked "BuildDir does not exist: $BuildDir" }
if ($Manifest -and -not (Test-Path $Manifest)) { Blocked "Manifest does not exist: $Manifest" }
if ($DoFlash -and -not $ExpectedSha) { Blocked "-DoFlash requires a trusted -ExpectedSha for the specific BIN" }
if ($ExpectedSha -and $ExpectedSha -notmatch '^[0-9A-Fa-f]{64}$') { Blocked "ExpectedSha must be a SHA-256 (64 hex chars)" }

function Resolve-StLinkCli {
  param([string]$Explicit)
  if ($Explicit) {
    if (Test-Path $Explicit) { return (Resolve-Path $Explicit).Path }
    return $null
  }
  $root = Join-Path $env:LOCALAPPDATA 'Arduino15\packages\stm32duino\tools\stm32tools'
  $preferred = Join-Path $root '2022.9.26\win\stlink\ST-LINK_CLI.exe'
  if (Test-Path $preferred) { return $preferred }
  if (Test-Path $root) {
    $found = Get-ChildItem -Path $root -Recurse -Filter 'ST-LINK_CLI.exe' -ErrorAction SilentlyContinue |
      Sort-Object FullName -Descending | Select-Object -First 1
    if ($found) { return $found.FullName }
  }
  return $null
}
$cli = Resolve-StLinkCli -Explicit $StLinkCli
if ($DoFlash) {
  if ($StLinkCli -and -not $cli) { Blocked "explicit -StLinkCli does not exist: $StLinkCli" }
  if (-not $cli) { Blocked "ST-LINK_CLI not found (no explicit -StLinkCli and no Arduino15 stm32tools install); flashing blocked" }
} elseif ($cli) {
  Write-Host "ST-LINK_CLI: $cli"
} else {
  Write-Host "ST-LINK_CLI: not found (dry-run without -DoFlash is allowed; flashing needs explicit -StLinkCli or an Arduino15 install)"
}

# One isolated staging copy of the build set; check and flash use only this copy.
$staging = Join-Path ([IO.Path]::GetTempPath()) ('rp_flash_' + [Guid]::NewGuid().ToString('N'))
$stagingBin = $null
try {
  New-Item -ItemType Directory -Force -Path $staging | Out-Null
  $names = @('pedals_stm32f103_hx711.ino.bin','pedals_stm32f103_hx711.ino.map','pedals_stm32f103_hx711.ino.elf','compile_commands.json','build.options.json')
  foreach ($n in $names) {
    $src = Join-Path $BuildDir $n
    if (Test-Path $src) { Copy-Item $src (Join-Path $staging $n) -Force }
    elseif ($n -ne 'pedals_stm32f103_hx711.ino.elf') { Blocked "required file missing in BuildDir: $src" }
  }
  $stagingManifest = ''
  if ($Manifest) {
    $stagingManifest = Join-Path $staging 'firmware_build_manifest.json'
    Copy-Item $Manifest $stagingManifest -Force
  }
  $stagingBin = Join-Path $staging 'pedals_stm32f103_hx711.ino.bin'

  $checkArgs = @('-ExecutionPolicy','Bypass','-File',$check,'-BuildDir',$staging,'-WriteAddr','0x08000000')
  if ($ExpectedSha) { $checkArgs += @('-ExpectedSha',$ExpectedSha) }
  if ($stagingManifest) { $checkArgs += @('-Manifest',$stagingManifest) }
  if ($DoFlash) { $checkArgs += @('-RequireExpectedSha') }
  & powershell @checkArgs
  $rc = $LASTEXITCODE
  if ($rc -ne 0) { Blocked "preflight failed (exit $rc). Flashing NOT performed." }

  # Re-verify the staging BIN hash immediately before any use.
  $recheck = (Get-FileHash $stagingBin -Algorithm SHA256).Hash.ToUpperInvariant()
  if ($ExpectedSha -and $recheck -ne $ExpectedSha.ToUpperInvariant()) {
    Blocked "staging BIN SHA changed between preflight and use: $recheck != $ExpectedSha"
  }

  if (-not $DoFlash) {
    if (-not $ExpectedSha) { Write-Host "DRY-RUN PASS (UNCONFIRMED SHA - local-build analysis, not a release gate)." }
    else { Write-Host "DRY-RUN PASS. No flashing (no -DoFlash); staging copy will be removed." }
    exit 0
  }

  Write-Host "PREFLIGHT OK (staging SHA re-verified: $recheck). Programming staging BIN at 0x08000000, pages 0..61..."
  & $cli -c SWD -SE 0 61 -P $stagingBin $WriteAddr -V after_programming
  exit $LASTEXITCODE
}
finally {
  if (Test-Path $staging) { Remove-Item $staging -Recurse -Force -ErrorAction SilentlyContinue }
}
