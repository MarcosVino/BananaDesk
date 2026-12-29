<#
.SYNOPSIS
    Publica uma nova versão do BananaDesk no GitHub (auto-update automático para todos os usuários!).
    Exemplo: .\scripts\publish-github.ps1 -Version 1.0.1 -Notes "v1.0.1: Novos efeitos"
#>
param(
    [string]$Version = "",
    [string]$Notes = ""
)

$ErrorActionPreference = "Stop"
$root = Resolve-Path (Join-Path $PSScriptRoot "..")
Push-Location $root
try {
    if (-not [string]::IsNullOrWhiteSpace($Version)) {
        & (Join-Path $PSScriptRoot "set-version.ps1") -Version $Version -Notes $Notes
    } else {
        $Version = (Get-Content (Join-Path $root "VERSION") -Raw).Trim()
    }

    & (Join-Path $PSScriptRoot "build-release.ps1")

    git add -A
    $pending = git status --porcelain
    if ($pending) {
        git commit -m "Release v$Version"
    }

    $tag = "v$Version"
    $existingTag = git tag -l $tag
    if (-not $existingTag) {
        git tag $tag
    }

    Write-Host "==> Enviando main e tag $tag para origin (GitHub Actions publicará a Release automaticamente)..." -ForegroundColor Cyan
    git push -u origin main
    git push origin $tag
    Write-Host "✅ Release $tag enviada! Acompanhe em: https://github.com/MarcosVino/BananaDesk/actions" -ForegroundColor Green
}
finally {
    Pop-Location
}
