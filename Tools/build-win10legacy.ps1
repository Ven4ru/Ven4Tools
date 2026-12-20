<#
.SYNOPSIS
Собирает комплект «Ven4Tools для Windows 10 без обновлений» (без флага CET_COMPAT) в
_release\legacy\ — локально, ничего не заливает.

.DESCRIPTION
На Windows 10 20H1–22H2 без обновлений (19041–19045, UBR ниже 6456) программы .NET 10
с флагом CET_COMPAT падают при старте (0x80131506). Лаунчер этой сборки собран без
CET_COMPAT (-p:Ven4Legacy=true, свои obj/bin) и сам выбирает клиента: на обновлённой
Windows — обычный, на старой — предлагает обновить Windows, а без обновления ставит
клиент без CET из манифеста cdn.ven4tools.ru/legacy/version.json (Services/LauncherEdition.cs).

Что получается в _release\legacy\:
  Ven4Tools-Client-X.Y.Z-win10legacy.zip      клиент без CET с офлайн-подписью;
  client-files\X.Y.Z\                          его файлы + подписанный client-manifest.json
                                               (блочное обновление, «Проверить и восстановить»);
  Ven4Tools.Setup-A.B.C-win10legacy.exe        установщик лаунчера (build_installer.ps1 -Legacy);
  lang\launcher-A.B.C-en.json                  английский пакет лаунчера редакции (свой, не обычный);
  version.json + version.json.sig              подписанный манифест (manifest_seq — auto, edition = win10legacy);
  SHA256SUMS.txt                               хеши.

Выкладка — только CDN и зеркало сайта, ни GitHub, ни git (скрипт ничего не заливает):
  *.zip, *.exe          → https://cdn.ven4tools.ru/releases/legacy/ и https://ven4tools.ru/releases/legacy/;
  client-files\X.Y.Z\*  → https://cdn.ven4tools.ru/releases/legacy/client-files/X.Y.Z/ и
                          https://ven4tools.ru/releases/legacy/client-files/X.Y.Z/;
                          (зеркало сайта отдаёт /releases/ прямо из /var/www/cdn/releases — один каталог на диске);
  lang\*.json           → https://cdn.ven4tools.ru/releases/legacy/lang/ (НЕ в releases/lang/ — там пакет обычного лаунчера);
  version.json(.sig)    → https://cdn.ven4tools.ru/legacy/ (последними, атомарно).

.EXAMPLE
.\Tools\build-win10legacy.ps1 -ClientVersion 7.0.0 -LauncherVersion 3.14.0 -ClientSource ..\Ven4Tools-wt-client700
#>
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$ClientVersion,

    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$LauncherVersion,

    # Не подписывать version.json (например, на машине без ключа).
    [switch]$NoManifestSignature,

    # Откуда собирать клиент: чистая рабочая копия на теге выпуска клиента (например,
    # git worktree add ..\Ven4Tools-wt-client700 v7.0.0 --detach). Клиент этой версии
    # должен совпадать с обычным выпуском по коду — отличаться только флагом CET. По
    # умолчанию — этот же репозиторий (годится для пробных сборок, не для выкладки).
    [string]$ClientSource = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root '_release\legacy'
New-Item -ItemType Directory -Force -Path $out | Out-Null

$cdn = 'https://cdn.ven4tools.ru'
$mirror = 'https://ven4tools.ru/releases'
$zipName = "Ven4Tools-Client-$ClientVersion-win10legacy.zip"
$setupName = "Ven4Tools.Setup-$LauncherVersion-win10legacy.exe"

# Флаг CET_COMPAT: бит 0 записи IMAGE_DEBUG_TYPE_EX_DLLCHARACTERISTICS (тип 20)
# отладочного каталога PE. Тот же разбор, что в лаунчере (Services/PeCetCompat.cs).
function Test-CetCompat([string]$Path) {
    $d = [IO.File]::ReadAllBytes($Path)
    $pe = [BitConverter]::ToInt32($d, 0x3C)
    $nsec = [BitConverter]::ToUInt16($d, $pe + 6)
    $optSize = [BitConverter]::ToUInt16($d, $pe + 20)
    $opt = $pe + 24
    $dirs = $opt + $(if ([BitConverter]::ToUInt16($d, $opt) -eq 0x20B) { 112 } else { 96 })
    $rva = [BitConverter]::ToUInt32($d, $dirs + 48)
    $size = [BitConverter]::ToUInt32($d, $dirs + 52)
    $secs = $opt + $optSize
    for ($i = 0; $i -lt $nsec; $i++) {
        $s = $secs + $i * 40
        $vsz = [BitConverter]::ToUInt32($d, $s + 8); $va = [BitConverter]::ToUInt32($d, $s + 12)
        $rsz = [BitConverter]::ToUInt32($d, $s + 16); $raw = [BitConverter]::ToUInt32($d, $s + 20)
        if ($rva -ge $va -and $rva -lt $va + [Math]::Max($vsz, $rsz)) {
            $o = $rva - $va + $raw
            for ($j = 0; $j -lt [Math]::Floor($size / 28); $j++) {
                $e = $o + $j * 28
                if ([BitConverter]::ToUInt32($d, $e + 12) -eq 20) {
                    $ptr = [BitConverter]::ToUInt32($d, $e + 24)
                    return ([BitConverter]::ToUInt32($d, $ptr) -band 1) -ne 0
                }
            }
        }
    }
    return $false
}

function Assert-NoCet([string]$Path) {
    if (Test-CetCompat $Path) { throw "В $Path стоит флаг CET_COMPAT — сборка для Windows 10 без обновлений не годится." }
    Write-Host "  без CET: $(Split-Path $Path -Leaf)"
}

function Get-Sha256([string]$Path) { (Get-FileHash $Path -Algorithm SHA256).Hash.ToLowerInvariant() }

# ----------------------------------------------------------------------------
# 1. Клиент
# ----------------------------------------------------------------------------
Write-Host "[1/5] Клиент $ClientVersion без CET..." -ForegroundColor Yellow
$clientDir = Join-Path $out "client_$ClientVersion"
if (Test-Path $clientDir) { Remove-Item $clientDir -Recurse -Force }
$clientRoot = if ($ClientSource) { (Resolve-Path $ClientSource).Path } else { $root }
if ($clientRoot -ne $root) {
    # В коде тега свойства Ven4Legacy нет: флаг снимается напрямую (CETCompat=false), а
    # чтобы apphost не взялся из старого obj, рабочая копия должна быть чистой.
    if (Test-Path (Join-Path $clientRoot 'Ven4Tools\obj')) {
        throw "В $clientRoot уже есть Ven4Tools\obj — нужна чистая рабочая копия на теге клиента (флаг CET живёт в apphost из obj)."
    }
    Write-Host "  код клиента: $clientRoot ($(git -C $clientRoot describe --tags --always))"
} else {
    # Своя папка obj редакции — с нуля: флаг CET_COMPAT живёт в apphost из obj.
    Remove-Item (Join-Path $root 'Ven4Tools\obj\win10legacy') -Recurse -Force -ErrorAction SilentlyContinue
}
dotnet publish (Join-Path $clientRoot 'Ven4Tools\Ven4Tools.csproj') `
    -c Release -r win-x64 --self-contained true `
    -p:Ven4Legacy=true -p:CETCompat=false "-p:Version=$ClientVersion" -o $clientDir --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish клиента завершился с ошибкой ($LASTEXITCODE)." }
Assert-NoCet (Join-Path $clientDir 'Ven4Tools.exe')

# Пакет перевода сверяется с той же рабочей копией, из которой собран клиент.
& (Join-Path $clientRoot 'Tools\export-language-pack.ps1') -Component client -Version $ClientVersion `
    -Binary (Join-Path $clientDir 'Ven4Tools.dll') -OutDir $out

$zipPath = Join-Path $out $zipName
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path (Join-Path $clientDir '*') -DestinationPath $zipPath
& (Join-Path $PSScriptRoot 'sign-client-archive.ps1') -ArchivePath $zipPath -Version $ClientVersion

# ----------------------------------------------------------------------------
# 2. Файлы клиента и подписанный файловый манифест (блочное обновление)
# ----------------------------------------------------------------------------
Write-Host "[2/5] client-files и client-manifest.json..." -ForegroundColor Yellow
$filesDir = Join-Path $out "client-files\$ClientVersion"
if (Test-Path $filesDir) { Remove-Item $filesDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $filesDir | Out-Null
Copy-Item (Join-Path $clientDir '*') $filesDir -Recurse
$cmSigner = Join-Path $PSScriptRoot 'ClientManifestSigner\bin\Release\net10.0\ClientManifestSigner.dll'
dotnet build (Join-Path $PSScriptRoot 'ClientManifestSigner\ClientManifestSigner.csproj') -c Release --nologo | Out-Null
$cm = Join-Path $out "client-manifest-$ClientVersion.json"
dotnet $cmSigner generate $clientDir $ClientVersion $cm
if ($LASTEXITCODE -ne 0) { throw "client-manifest.json не построен." }
dotnet $cmSigner $cm "$env:USERPROFILE\.ven4tools\client-manifest-signing-private.pem"
if (-not (Test-Path "$cm.sig")) { throw "client-manifest.json не подписан." }
dotnet $cmSigner verify $cm "$cm.sig" (Join-Path $PSScriptRoot 'ClientManifestSigner\client-manifest-signing-public.pem')
if ($LASTEXITCODE -ne 0) { throw "Подпись client-manifest.json не прошла проверку." }
Move-Item $cm (Join-Path $filesDir 'client-manifest.json') -Force
Move-Item "$cm.sig" (Join-Path $filesDir 'client-manifest.json.sig') -Force

# ----------------------------------------------------------------------------
# 3. Лаунчер и установщик
# ----------------------------------------------------------------------------
Write-Host "[3/5] Лаунчер $LauncherVersion без CET..." -ForegroundColor Yellow
& (Join-Path $root 'build_installer.ps1') -Version $LauncherVersion -Legacy
$launcherExe = Join-Path $root 'Ven4Tools.Launcher\bin\win10legacy\Release\net10.0-windows\win-x64\publish\Ven4Tools.Launcher.exe'
Assert-NoCet $launcherExe
$setupPath = Join-Path $out $setupName
if (-not (Test-Path $setupPath)) { throw "Нет установщика $setupPath" }
# Языковой пакет лаунчера редакции — свой (в нём строки окон обновления Windows, хеш вшит в exe).
# Обычный пакет той же версии лежит в releases/lang/ и под его именем этот класть нельзя —
# сломался бы английский у обычного лаунчера. Адреса редакции: releases/legacy/lang/ (LauncherLanguage).
$langSrc = Join-Path $out "Ven4Tools-Launcher-$LauncherVersion-lang-en.json"
if (-not (Test-Path $langSrc)) { throw "Нет языкового пакета лаунчера $langSrc" }
$langDir = Join-Path $out 'lang'
New-Item -ItemType Directory -Force -Path $langDir | Out-Null
$langPath = Join-Path $langDir "launcher-$LauncherVersion-en.json"
Copy-Item $langSrc $langPath -Force

# ----------------------------------------------------------------------------
# 4. version.json редакции
# ----------------------------------------------------------------------------
Write-Host "[4/5] version.json редакции..." -ForegroundColor Yellow
$manifest = [ordered]@{
    client = [ordered]@{
        version                   = $ClientVersion
        zip_url                   = "$cdn/releases/legacy/$zipName"
        zip_mirror_hosting        = "$mirror/legacy/$zipName"
        zip_sha256                = Get-Sha256 $zipPath
        manifest_url              = "$cdn/releases/legacy/client-files/$ClientVersion/client-manifest.json"
        manifest_signature_url    = "$cdn/releases/legacy/client-files/$ClientVersion/client-manifest.json.sig"
        files_base_url            = "$cdn/releases/legacy/client-files/$ClientVersion/"
        files_base_mirror_hosting = "$mirror/legacy/client-files/$ClientVersion/"
    }
    launcher = [ordered]@{
        version              = $LauncherVersion
        setup_url            = "$cdn/releases/legacy/$setupName"
        setup_mirror_hosting = "$mirror/legacy/$setupName"
        setup_sha256         = Get-Sha256 $setupPath
        installed_exe_sha256 = Get-Sha256 $launcherExe
    }
    # Редакция: лаунчер 3.15+ по адресу legacy/version.json принимает только её (ManifestEdition).
    edition                  = 'win10legacy'
    cdn_ip                   = '138.16.152.133'
    revokedClientHashes      = @()
    historicalClientArchives = @()
    updated_at               = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
}
$versionJson = Join-Path $out 'version.json'
[IO.File]::WriteAllText($versionJson, ($manifest | ConvertTo-Json -Depth 5), (New-Object Text.UTF8Encoding($false)))

if (-not $NoManifestSignature) {
    $umDir = Join-Path $PSScriptRoot 'UpdateManifestSigner'
    dotnet build (Join-Path $umDir 'UpdateManifestSigner.csproj') -c Release --nologo | Out-Null
    $um = Join-Path $umDir 'bin\Release\net10.0\UpdateManifestSigner.dll'
    dotnet $um edit $versionJson --seq auto
    if ($LASTEXITCODE -ne 0) { throw "manifest_seq не проставлен." }
    Remove-Item "$versionJson.sig" -ErrorAction SilentlyContinue
    dotnet $um $versionJson "$env:USERPROFILE\.ven4tools\update-manifest-signing-private.pem"
    if (-not (Test-Path "$versionJson.sig")) { throw "version.json не подписан." }
    dotnet $um verify $versionJson "$versionJson.sig" "$env:USERPROFILE\.ven4tools\update-manifest-signing-public.pem"
    if ($LASTEXITCODE -ne 0) { throw "Подпись version.json не прошла проверку." }
}

# ----------------------------------------------------------------------------
# 5. SHA256SUMS
# ----------------------------------------------------------------------------
Write-Host "[5/5] SHA256SUMS.txt..." -ForegroundColor Yellow
$lines = @(
    "$(Get-Sha256 $zipPath)  $zipName",
    "$(Get-Sha256 $setupPath)  $setupName",
    "$(Get-Sha256 $launcherExe)  win10legacy/Ven4Tools.Launcher.exe",
    "$(Get-Sha256 $langPath)  lang/launcher-$LauncherVersion-en.json"
)
[IO.File]::WriteAllText((Join-Path $out 'SHA256SUMS.txt'), (($lines -join "`n") + "`n"), (New-Object Text.UTF8Encoding($false)))
Get-Content (Join-Path $out 'SHA256SUMS.txt')
Write-Host "Готово: $out (ничего не залито)" -ForegroundColor Green
