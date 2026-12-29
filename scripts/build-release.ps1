<#
.SYNOPSIS
    Compila o kit completo de distribuição do BananaDesk (ultra leve):
      1. dist\BananaDesk.exe       — executável único (~1.2 MB) usado pelo auto-updater
      2. dist\BananaDesk-Setup.exe — instalador customizado nativo BananaLab (~2 MB)
      3. dist\BananaDesk-Setup.zip — versão ZIP (caso o Discord bloqueie .exe)
    Sincroniza automaticamente SHA-256 e tamanho em version.json!
#>
$ErrorActionPreference = "Stop"
$root = Resolve-Path (Join-Path $PSScriptRoot "..")
$distDir = Join-Path $root "dist"
$stageDir = Join-Path $distDir "stage"
$installerDir = Join-Path $root "installer"

New-Item -ItemType Directory -Force -Path $distDir, $stageDir | Out-Null

Write-Host "==> [1/3] Publicando BananaDesk.exe em arquivo único (ultra leve)..." -ForegroundColor Cyan
dotnet publish (Join-Path $root "VoxDeck\VoxDeck.csproj") `
    -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=None -p:DebugSymbols=false `
    -o $stageDir
if ($LASTEXITCODE -ne 0) { throw "Falha ao publicar BananaDesk.exe." }

$stagedExe = Join-Path $stageDir "BananaDesk.exe"
$distExe = Join-Path $distDir "BananaDesk.exe"
Copy-Item $stagedExe $distExe -Force

$exeMB = [math]::Round((Get-Item $distExe).Length / 1MB, 2)
$exeSha256 = (Get-FileHash -Path $distExe -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host "    BananaDesk.exe: $exeMB MB | SHA-256: $exeSha256" -ForegroundColor Green

Write-Host "==> [2/3] Compilando instalador customizado nativo (BananaDesk-Setup.exe)..." -ForegroundColor Cyan
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) { throw "Visual Studio / Build Tools (vswhere.exe) não encontrado." }
$vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vsPath) { $vsPath = & $vswhere -latest -property installationPath }
$vcvars = Join-Path $vsPath "VC\Auxiliary\Build\vcvars64.bat"
if (-not (Test-Path $vcvars)) { throw "vcvars64.bat não encontrado em $vsPath." }

$setupExe = Join-Path $distDir "BananaDesk-Setup.exe"
$batContent = @"
call "$vcvars" >nul
cd /d "$installerDir"
rc.exe /nologo /fo setup.res setup.rc
if errorlevel 1 exit /b 1
cl.exe /nologo /std:c++20 /O1 /Os /MT /EHsc /utf-8 /DNDEBUG ^
  BananaDeskSetup.cpp setup.res ^
  user32.lib gdi32.lib gdiplus.lib shell32.lib ole32.lib uuid.lib advapi32.lib dwmapi.lib winhttp.lib ^
  /link /SUBSYSTEM:WINDOWS /OPT:REF /OPT:ICF /OUT:"$setupExe"
if errorlevel 1 exit /b 1
del /q BananaDeskSetup.obj setup.res 2>nul
"@

$batFile = Join-Path $env:TEMP "build_bananadesk_setup.bat"
[System.IO.File]::WriteAllText($batFile, $batContent, [System.Text.Encoding]::ASCII)
cmd.exe /c "`"$batFile`""
if ($LASTEXITCODE -ne 0) { throw "Falha ao compilar BananaDesk-Setup.exe." }

$setupMB = [math]::Round((Get-Item $setupExe).Length / 1MB, 2)
$setupZip = Join-Path $distDir "BananaDesk-Setup.zip"
if (Test-Path $setupZip) { Remove-Item $setupZip -Force }
Compress-Archive -Path $setupExe -DestinationPath $setupZip -Force
$zipMB = [math]::Round((Get-Item $setupZip).Length / 1MB, 2)

Write-Host "==> [3/3] Sincronizando SHA-256 e tamanho em version.json..." -ForegroundColor Cyan
$verJsonPath = Join-Path $root "version.json"
if (Test-Path $verJsonPath) {
    $vj = Get-Content $verJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $vj.sha256 = $exeSha256
    $vj.size = "~$exeMB MB"
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($verJsonPath, ($vj | ConvertTo-Json -Depth 4), $utf8NoBom)
}

Write-Host ""
Write-Host "Kit BananaDesk gerado com sucesso!" -ForegroundColor Yellow
Write-Host "  • Instalador: $setupExe ($setupMB MB)" -ForegroundColor Green
Write-Host "  • ZIP (Discord): $setupZip ($zipMB MB)" -ForegroundColor Green
Write-Host "  • Binário Auto-Update: $distExe ($exeMB MB)" -ForegroundColor Green
Write-Host "  • SHA-256: $exeSha256" -ForegroundColor Cyan
