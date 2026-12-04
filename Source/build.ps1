param(
    [Parameter(Mandatory = $false)]
    [string]$CompilerPath = "AtlusScriptCompiler.exe"
)

$ErrorActionPreference = "Stop"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$modRoot   = Split-Path -Parent $scriptDir
$inFlow    = Join-Path $scriptDir "PLAYERAI.flow"
$outPakBf  = Join-Path $modRoot "TacticsOverhaul\FEmulator\PAK\BATTLE\RESIDENT_COMMON.PAC\script\PlayerAI.bf"
$outCpkBf  = Join-Path $modRoot "TacticsOverhaul\P5REssentials\CPK\TacticsOverhaul\BATTLE\SCRIPT\PLAYERAI.BF"

New-Item -ItemType Directory -Force -Path (Split-Path -Parent $outPakBf) | Out-Null
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $outCpkBf) | Out-Null

Write-Host "Compiling $inFlow -> $outPakBf (V3BE / P5R / P5R_EFIGS)..."
& $CompilerPath -In $inFlow -Out $outPakBf -Compile -OutFormat V3BE -Library P5R -Encoding P5R_EFIGS
if ($LASTEXITCODE -ne 0) {
    throw "AtlusScriptCompiler exited with code $LASTEXITCODE"
}
Copy-Item $outPakBf $outCpkBf -Force
Write-Host "Done! Output size: $((Get-Item $outPakBf).Length) bytes"
