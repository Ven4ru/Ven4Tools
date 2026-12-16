# ============================================================================
# build_installer.ps1 — сборка установщика Ven4Tools Launcher
# ============================================================================
# Использование (из корня репозитория):
#   .\build_installer.ps1 -Version "2.1.0"
#
# Делает:
#   1. dotnet publish лаунчера (Release, win-x64, self-contained, single-file)
#      с прошивкой версии через -p:Version (csproj не редактируется);
#   2. Компилирует installer\Ven4Tools.Setup.nsi через makensis
#      → _release\Ven4Tools.Setup-X.Y.Z.exe.
#
# Единственный публикуемый исполняемый ассет — установщик Ven4Tools.Setup-X.Y.Z.exe.
# Отдельный «голый» Ven4Tools.Launcher-X.Y.Z.exe больше не собирается: лаунчер
# самообновляется, скачивая и запуская тот же Setup в тихом режиме обновления
# (см. LauncherUpdateService.DownloadAndRunSetupUpdateAsync и installer\Ven4Tools.Setup.nsi).
#
# -Legacy — версия для Windows 10 20H1–22H2 без обновлений: лаунчер без флага CET_COMPAT
# (-p:Ven4Legacy=true, свои obj/bin), установщик с /DWIN10_LEGACY →
# _release\legacy\Ven4Tools.Setup-X.Y.Z-win10legacy.exe. Обновляется только по своему
# манифесту cdn.ven4tools.ru/legacy/version.json (см. Services/LauncherEdition.cs).
#
# Требования: .NET 10 SDK, NSIS 3.x (winget install NSIS.NSIS).
# Совместим с Windows PowerShell 5.1 и PowerShell 7.
# ============================================================================

param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version,

    [switch]$Legacy
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

Write-Host ""
Write-Host "=== Сборка установщика Ven4Tools Launcher $Version ===" -ForegroundColor Cyan

# ----------------------------------------------------------------------------
# 0. Проверка окружения
# ----------------------------------------------------------------------------
$csproj = Join-Path $root "Ven4Tools.Launcher\Ven4Tools.Launcher.csproj"
$nsiScript = Join-Path $root "installer\Ven4Tools.Setup.nsi"

if (-not (Test-Path $csproj)) {
    throw "Не найден проект лаунчера: $csproj. Запускайте скрипт из корня репозитория."
}
if (-not (Test-Path $nsiScript)) {
    throw "Не найден NSIS-скрипт: $nsiScript"
}

# Поиск makensis: сначала PATH, затем стандартные папки установки NSIS
$makensis = $null
$cmd = Get-Command makensis -ErrorAction SilentlyContinue
if ($null -ne $cmd) {
    $makensis = $cmd.Source
} else {
    $candidates = @(
        (Join-Path ${env:ProgramFiles(x86)} "NSIS\makensis.exe"),
        (Join-Path $env:ProgramFiles "NSIS\makensis.exe"),
        (Join-Path $env:LOCALAPPDATA "Programs\NSIS\makensis.exe")
    )
    foreach ($candidate in $candidates) {
        if (Test-Path $candidate) { $makensis = $candidate; break }
    }
}
if ($null -eq $makensis) {
    throw "makensis.exe не найден. Установите NSIS: winget install NSIS.NSIS (или https://nsis.sourceforge.io)"
}
Write-Host "makensis: $makensis"

# ----------------------------------------------------------------------------
# 1. Публикация лаунчера
# ----------------------------------------------------------------------------
Write-Host ""
Write-Host "[1/2] dotnet publish (Release, win-x64, self-contained)..." -ForegroundColor Yellow

# Версия для Windows 10 без обновлений: свои obj/bin (см. csproj), и её obj чистится перед
# сборкой — флаг CET_COMPAT живёт в apphost, а apphost берётся из obj.
$editionArgs = @()
if ($Legacy) {
    Remove-Item (Join-Path $root "Ven4Tools.Launcher\obj\win10legacy") -Recurse -Force -ErrorAction SilentlyContinue
    $editionArgs = @('-p:Ven4Legacy=true')
}
dotnet publish $csproj `
    -c Release `
    -r win-x64 `
    --self-contained true `
    @editionArgs `
    "-p:Version=$Version" `
    "-p:AssemblyVersion=$Version" `
    "-p:FileVersion=$Version"

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish завершился с ошибкой (код $LASTEXITCODE)."
}

$binRoot = if ($Legacy) { "Ven4Tools.Launcher\bin\win10legacy\Release" } else { "Ven4Tools.Launcher\bin\Release" }
$publishDir = Join-Path $root "$binRoot\net10.0-windows\win-x64\publish"
$publishedExe = Join-Path $publishDir "Ven4Tools.Launcher.exe"
if (-not (Test-Path $publishedExe)) {
    throw "После publish не найден exe: $publishedExe"
}

# Контроль: версия в exe должна совпадать с запрошенной
$fileVersion = (Get-Item $publishedExe).VersionInfo.FileVersion
Write-Host "Опубликован exe, FileVersion = $fileVersion"
# Сравнение по целому компоненту: голый StartsWith("2.1.1") принимал и "2.1.10.0".
if ($fileVersion -ne $Version -and -not $fileVersion.StartsWith("$Version.", [StringComparison]::Ordinal)) {
    throw "Версия exe ($fileVersion) не совпадает с запрошенной ($Version)."
}

# ----------------------------------------------------------------------------
# 2. Компиляция установщика NSIS
# ----------------------------------------------------------------------------
Write-Host ""
Write-Host "[2/2] makensis..." -ForegroundColor Yellow

$releaseDir = if ($Legacy) { Join-Path $root "_release\legacy" } else { Join-Path $root "_release" }
New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null

$setupAsset = if ($Legacy) {
    Join-Path $releaseDir "Ven4Tools.Setup-$Version-win10legacy.exe"
} else {
    Join-Path $releaseDir "Ven4Tools.Setup-$Version.exe"
}

# Английский языковой пакет лаунчера: тот же файл вшивается в установщик (ставится, если
# при установке выбран английский) и публикуется отдельно — для тех, кто сменит язык
# позже. Скрипт заодно сверяет, что пакет в репозитории — тот, с которым собран exe.
& (Join-Path $root "Tools\export-language-pack.ps1") -Component launcher -Version $Version -Binary $publishedExe -OutDir $releaseDir

# /INPUTCHARSET UTF8 — в .nsi русские строки в кодировке UTF-8
$nsisArgs = @("/INPUTCHARSET", "UTF8", "/DVERSION=$Version", "/DPUBLISH_DIR=$publishDir", "/DOUTFILE=$setupAsset")
if ($Legacy) { $nsisArgs += "/DWIN10_LEGACY" }
& $makensis @nsisArgs $nsiScript

if ($LASTEXITCODE -ne 0) {
    throw "makensis завершился с ошибкой (код $LASTEXITCODE)."
}
if (-not (Test-Path $setupAsset)) {
    throw "Установщик не создан: $setupAsset"
}

# ----------------------------------------------------------------------------
# Итог
# ----------------------------------------------------------------------------
$setupSizeMb = [math]::Round((Get-Item $setupAsset).Length / 1MB, 1)

Write-Host ""
Write-Host "=== Готово ===" -ForegroundColor Green
Write-Host "Установщик: $setupAsset ($setupSizeMb МБ)"
Write-Host ""
Write-Host "Проверка установки после запуска установщика:"
Write-Host ".\tests\scripts\verify_launcher_install.ps1 -ExpectedVersion $Version"
