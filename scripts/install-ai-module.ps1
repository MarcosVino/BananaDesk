<#
.SYNOPSIS
    Instalador sob demanda do Módulo IA (Seed-VC) do BananaDesk.
    Só roda se o usuário decidir ativar a Clonagem de Voz por IA — mantendo o app base ultra leve (~2 MB).
#>
param(
    [string]$TargetDir = "$env:LOCALAPPDATA\BananaDesk\ai-worker"
)

$ErrorActionPreference = "Stop"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

Write-Output "[1/5] Preparando pasta do Módulo IA em $TargetDir..."
New-Item -ItemType Directory -Force -Path $TargetDir | Out-Null

# Locate bundled voxdeck_ai_server.py beside script or app
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$serverCandidates = @(
    (Join-Path $scriptDir "voxdeck_ai_server.py"),
    (Join-Path $scriptDir "..\ai-worker\voxdeck_ai_server.py"),
    "$env:LOCALAPPDATA\BananaDesk\ai-worker\voxdeck_ai_server.py"
)
$destServer = Join-Path $TargetDir "voxdeck_ai_server.py"
if (-not (Test-Path $destServer)) {
    foreach ($c in $serverCandidates) {
        if (Test-Path $c) { Copy-Item $c $destServer -Force; break }
    }
}
if (-not (Test-Path $destServer)) {
    Write-Output "Baixando servidor IA oficial do GitHub..."
    Invoke-WebRequest -Uri "https://raw.githubusercontent.com/MarcosVino/BananaDesk/main/ai-worker/voxdeck_ai_server.py" -OutFile $destServer -UseBasicParsing
}

# 2. Ensure Python 3.12 is available (uses system Python 3.10-3.12 if present, otherwise downloads official Python 3.12)
$pyExe = $null
foreach ($cmd in @("py -3.12", "python")) {
    try {
        $ver = & cmd /c "$cmd --version 2>&1"
        if ($ver -match "Python 3\.(10|11|12)\.") {
            $pyExe = (& cmd /c "$cmd -c `"import sys; print(sys.executable)`"").Trim()
            break
        }
    } catch {}
}

if (-not $pyExe -or -not (Test-Path $pyExe)) {
    Write-Output "[2/5] Instalando Python 3.12 via winget (uma única vez)..."
    winget install --id Python.Python.3.12 --silent --accept-package-agreements --accept-source-agreements | Out-Null
    $pyExe = "$env:LOCALAPPDATA\Programs\Python\Python312\python.exe"
    if (-not (Test-Path $pyExe)) {
        throw "Python 3.12 não foi encontrado. Instale Python 3.12 em python.org e tente novamente."
    }
} else {
    Write-Output "[2/5] Python compatível encontrado: $pyExe"
}

# 3. Download Seed-VC code (zipball — works even without git installed!)
$seedDir = Join-Path $TargetDir "seed-vc"
if (-not (Test-Path (Join-Path $seedDir "modules\commons.py"))) {
    Write-Output "[3/5] Baixando módulos open-source do Seed-VC..."
    $zipPath = Join-Path $env:TEMP "bananadesk_seedvc.zip"
    Invoke-WebRequest -Uri "https://github.com/Plachtaa/seed-vc/archive/refs/heads/main.zip" -OutFile $zipPath -UseBasicParsing
    $extractTmp = Join-Path $env:TEMP "bananadesk_seedvc_tmp"
    if (Test-Path $extractTmp) { Remove-Item $extractTmp -Recurse -Force }
    Expand-Archive -Path $zipPath -DestinationPath $extractTmp -Force
    $inner = Get-ChildItem $extractTmp -Directory | Select-Object -First 1
    if (Test-Path $seedDir) { Remove-Item $seedDir -Recurse -Force }
    Move-Item $inner.FullName $seedDir
    Remove-Item $zipPath, $extractTmp -Recurse -Force -ErrorAction SilentlyContinue
} else {
    Write-Output "[3/5] Módulos Seed-VC já presentes."
}

# 4. Create isolated venv and install PyTorch (CUDA 12.6 if NVIDIA GPU detected, else lightweight CPU build)
$venvDir = Join-Path $TargetDir ".venv"
$venvPy = Join-Path $venvDir "Scripts\python.exe"
if (-not (Test-Path $venvPy)) {
    Write-Output "[4/5] Criando ambiente isolado do Módulo IA..."
    & $pyExe -m venv $venvDir
}

$hasNvidia = $false
try {
    $smi = Get-Command nvidia-smi -ErrorAction SilentlyContinue
    if ($smi) { & nvidia-smi -L | Out-Null; if ($LASTEXITCODE -eq 0) { $hasNvidia = $true } }
} catch {}

Write-Output "[4/5] Instalando PyTorch ($(if ($hasNvidia) { 'NVIDIA CUDA 12.6 GPU' } else { 'CPU' })) — pode levar alguns minutos..."
& $venvPy -m pip install --upgrade pip --quiet
if ($hasNvidia) {
    & $venvPy -m pip install torch torchaudio --index-url https://download.pytorch.org/whl/cu126 --quiet
} else {
    & $venvPy -m pip install torch torchaudio --quiet
}
if ($LASTEXITCODE -ne 0) { throw "Erro ao instalar PyTorch." }

Write-Output "[5/5] Instalando bibliotecas de áudio e transformers..."
& $venvPy -m pip install "transformers>=4.44,<4.50" "huggingface-hub>=0.26" scipy soundfile munch einops pyyaml tqdm numpy --quiet
if ($LASTEXITCODE -ne 0) { throw "Erro ao instalar dependências de áudio." }

Write-Output "Módulo IA do BananaDesk instalado com sucesso!"
