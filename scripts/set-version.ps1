param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version,
    [string]$Notes = ""
)

$ErrorActionPreference = "Stop"
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
$Parts = $Version.Split(".")
$CommaVer = "$($Parts[0]),$($Parts[1]),$($Parts[2]),0"
$Dot4Ver = "$Version.0"
$Utf8NoBom = New-Object System.Text.UTF8Encoding($false)

function Replace-InFile([string]$RelPath, [string]$Pattern, [string]$Replacement) {
    $Full = Join-Path $RepoRoot $RelPath
    $Raw = [System.IO.File]::ReadAllText($Full, [System.Text.Encoding]::UTF8)
    $Next = [regex]::Replace($Raw, $Pattern, $Replacement)
    if ($Raw -ne $Next) {
        [System.IO.File]::WriteAllText($Full, $Next, $Utf8NoBom)
        Write-Host "[OK] Updated $RelPath" -ForegroundColor Green
    }
}

[System.IO.File]::WriteAllText((Join-Path $RepoRoot "VERSION"), "$Version`n", $Utf8NoBom)
Write-Host "[OK] Updated VERSION -> $Version" -ForegroundColor Green

Replace-InFile "VoxDeck\VoxDeck.csproj" "<Version>[^<]+</Version>" "<Version>$Version</Version>"
Replace-InFile "VoxDeck\VoxDeck.csproj" "<AssemblyVersion>[^<]+</AssemblyVersion>" "<AssemblyVersion>$Dot4Ver</AssemblyVersion>"
Replace-InFile "VoxDeck\VoxDeck.csproj" "<FileVersion>[^<]+</FileVersion>" "<FileVersion>$Dot4Ver</FileVersion>"
Replace-InFile "VoxDeck\AppUpdater.cs" 'public const string CurrentVersion = "[^"]+";' "public const string CurrentVersion = `"$Version`";"
Replace-InFile "installer\BananaDeskSetup.cpp" 'static constexpr const wchar_t\* kAppVersion = L"[^"]+";' "static constexpr const wchar_t* kAppVersion = L`"$Version`";"
Replace-InFile "installer\setup.rc" "FILEVERSION \d+,\d+,\d+,\d+" "FILEVERSION $CommaVer"
Replace-InFile "installer\setup.rc" "PRODUCTVERSION \d+,\d+,\d+,\d+" "PRODUCTVERSION $CommaVer"
Replace-InFile "installer\setup.rc" 'VALUE "FileVersion", "[^"]+"' "VALUE `"FileVersion`", `"$Dot4Ver`""
Replace-InFile "installer\setup.rc" 'VALUE "ProductVersion", "[^"]+"' "VALUE `"ProductVersion`", `"$Dot4Ver`""
Replace-InFile "installer\setup.manifest" 'assemblyIdentity version="[^"]+"' "assemblyIdentity version=`"$Dot4Ver`""

$verJsonPath = Join-Path $RepoRoot "version.json"
if (Test-Path $verJsonPath) {
    $vj = Get-Content $verJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $vj.version = $Version
    $vj.url = "https://github.com/MarcosVino/BananaDesk/releases/download/v$Version/BananaDesk.exe"
    $vj.setupUrl = "https://github.com/MarcosVino/BananaDesk/releases/download/v$Version/BananaDesk-Setup.exe"
    if (-not [string]::IsNullOrWhiteSpace($Notes)) { $vj.notes = $Notes }
    [System.IO.File]::WriteAllText($verJsonPath, ($vj | ConvertTo-Json -Depth 4), $Utf8NoBom)
    Write-Host "[OK] Updated version.json" -ForegroundColor Green
}

Write-Host "`nAll BananaDesk version files synchronized to v$Version." -ForegroundColor Cyan
