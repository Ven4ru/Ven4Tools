<#
.SYNOPSIS
    Выкладывает архив клиента и/или установщик лаунчера на CDN и обновляет version.json.

.DESCRIPTION
    Раньше выкладка шла руками: scp файла, правка version.json в редакторе, перенос
    прежней версии клиента в historicalClientArchives, затем deploy-version-manifest.ps1.
    Для лаунчера скрипта не было вовсе. Каждая ручная правка манифеста — шанс потерять
    поле или оставить старый хеш, а ошибка в version.json ломает обновление у всех.

    Скрипт делает то же самое одной командой:
      1. Берёт за основу ЖИВОЙ version.json с CDN (локальная копия не версионируется
         и легко отстаёт — см. защиту от отката в deploy-version-manifest.ps1).
      2. Атомарно заливает переданные файлы в /var/www/cdn/releases (.tmp + mv)
         и сверяет SHA256 на сервере с локальным.
      3. Меняет в манифесте только блоки выкладываемых компонентов. Для клиента
         список historicalClientArchives очищается: публикуется только текущая сборка.
      4. Подписывает и выкладывает манифест через deploy-version-manifest.ps1
         (там же — публичная проверка подписи).
      5. Проверяет публичную доступность файлов по адресам из манифеста.
      6. Убирает с сервера прежнюю сборку выкладываемого компонента: на CDN лежат
         только текущие архив клиента и установщик лаунчера.

    Вместе с архивом клиента или установщиком выкладывается английский языковой пакет
    этой сборки (releases/lang/<программа>-<версия>-en.json): программа скачивает его,
    когда пользователь выбирает английский. Пакеты прежних версий с сервера не
    убираются — они нужны тем, кто ещё не обновился.

    Файлы дельта-обновления клиента (client-files/<версия>/) этот скрипт не
    выкладывает — сначала Tools\deploy-client-manifest.ps1. Если манифеста файлов
    новой версии на CDN нет, выкладка клиента останавливается: иначе лаунчер
    получил бы ссылку на несуществующий манифест.

.PARAMETER ClientZip
    Подписанный архив клиента Ven4Tools-Client-X.Y.Z.zip (после sign-client-archive.ps1).

.PARAMETER LauncherSetup
    Установщик лаунчера Ven4Tools.Setup-X.Y.Z.exe.

.PARAMETER LauncherExe
    Ven4Tools.Launcher.exe, упакованный в этот установщик (build_installer.ps1 берёт его из
    Ven4Tools.Launcher\bin\Release\net10.0-windows\win-x64\publish). Его SHA256 пишется в
    launcher.installed_exe_sha256 — по нему «Проверить подлинность» сверяет установленный лаунчер.
    Без ключа поле убирается, чтобы не остался хеш прежней версии.

.PARAMETER VersionJsonPath
    Куда сохранить собранный манифест перед подписью. По умолчанию — version.json
    в корне репозитория (в .gitignore).

.PARAMETER SkipClientFilesCheck
    Не требовать манифест файлов клиента на CDN. Поля manifest_url и files_base_*
    тогда из блока клиента убираются, и лаунчер обновляет клиента полным архивом.

.PARAMETER SkipLanguagePack
    Не выкладывать английский языковой пакет. Без ключа пакет обязателен: он должен
    лежать рядом с выкладываемым файлом (его кладёт Tools\export-language-pack.ps1,
    а для лаунчера — build_installer.ps1).

.EXAMPLE
    .\Tools\deploy-cdn-release.ps1 -ClientZip .\_release\Ven4Tools-Client-5.4.0.zip

.EXAMPLE
    .\Tools\deploy-cdn-release.ps1 -LauncherSetup .\_release\Ven4Tools.Setup-3.12.0.exe `
        -LauncherExe .\Ven4Tools.Launcher\bin\Release\net10.0-windows\win-x64\publish\Ven4Tools.Launcher.exe

.NOTES
    Требуется SSH-алиас "jump" (тот же, что у deploy-version-manifest.ps1).
#>
param(
    [string]$ClientZip,
    [string]$LauncherSetup,
    [string]$LauncherExe,
    [string]$VersionJsonPath = (Join-Path $PSScriptRoot '..\version.json'),
    [switch]$SkipClientFilesCheck,
    [switch]$SkipLanguagePack
)

$ErrorActionPreference = 'Stop'

$CdnBase = 'https://cdn.ven4tools.ru'
$MirrorBase = 'https://ven4tools.ru'
$GitHubBase = 'https://github.com/Ven4ru/Ven4Tools/releases/download'
$RemoteReleases = '/var/www/cdn/releases'
$RemoteClientFiles = '/var/www/cdn/client-files'

if (-not $ClientZip -and -not $LauncherSetup) {
    throw 'Нечего выкладывать: укажите -ClientZip и/или -LauncherSetup.'
}

function Get-ArtifactVersion {
    param([string]$Path, [string]$Pattern, [string]$Kind)

    if (-not (Test-Path -LiteralPath $Path)) { throw "Файл не найден: $Path" }
    $name = Split-Path -Leaf $Path
    $match = [regex]::Match($name, $Pattern)
    if (-not $match.Success) { throw "Имя файла $Kind не по шаблону: $name" }
    return $match.Groups['version'].Value
}

function Publish-Artifact {
    <# Атомарная заливка и сверка хеша на сервере. Возвращает SHA256 в нижнем регистре. #>
    param([string]$Path)

    $name = Split-Path -Leaf $Path
    $sha = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host "Заливка $name (sha256 $sha)..."

    # $ErrorActionPreference=Stop не распространяется на нативные exe — код возврата
    # проверяется явно после каждого вызова.
    scp $Path "jump:$RemoteReleases/$name.tmp"
    if ($LASTEXITCODE -ne 0) { throw "Заливка $name не удалась — scp завершился с кодом $LASTEXITCODE." }

    $remote = ssh jump "sha256sum '$RemoteReleases/$name.tmp' | cut -d' ' -f1"
    if ($LASTEXITCODE -ne 0) { throw "Не удалось посчитать хеш $name на сервере — ssh завершился с кодом $LASTEXITCODE." }
    if (([string]$remote).Trim() -ne $sha) {
        ssh jump "rm -f '$RemoteReleases/$name.tmp'" | Out-Null
        throw "SHA256 $name на сервере не совпал с локальным: $remote против $sha. Временный файл удалён."
    }

    ssh jump "chmod 644 '$RemoteReleases/$name.tmp' && mv '$RemoteReleases/$name.tmp' '$RemoteReleases/$name'"
    if ($LASTEXITCODE -ne 0) { throw "Не удалось переименовать $name на сервере — ssh завершился с кодом $LASTEXITCODE." }
    return $sha
}

function Publish-LanguagePack {
    <# Языковой пакет сборки: лежит рядом с релизным файлом. Возвращает публичные адреса. #>
    param([string]$ArtifactPath, [string]$Component, [string]$Version)

    $kind = if ($Component -eq 'launcher') { 'Launcher' } else { 'Client' }
    $local = Join-Path (Split-Path -Parent (Resolve-Path -LiteralPath $ArtifactPath).Path) "Ven4Tools-$kind-$Version-lang-en.json"
    if (-not (Test-Path -LiteralPath $local)) {
        throw "Языковой пакет не найден: $local. Сначала Tools\export-language-pack.ps1 " +
              '(он сверит пакет со сборкой), либо ключ -SkipLanguagePack.'
    }

    $name = "$Component-$Version-en.json"
    $sha = (Get-FileHash -LiteralPath $local -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host "Заливка языкового пакета $name (sha256 $sha)..."

    ssh jump "mkdir -p '$RemoteReleases/lang'"
    if ($LASTEXITCODE -ne 0) { throw "Не удалось создать папку языковых пакетов на сервере — ssh завершился с кодом $LASTEXITCODE." }
    scp $local "jump:$RemoteReleases/lang/$name.tmp"
    if ($LASTEXITCODE -ne 0) { throw "Заливка $name не удалась — scp завершился с кодом $LASTEXITCODE." }

    $remote = ssh jump "sha256sum '$RemoteReleases/lang/$name.tmp' | cut -d' ' -f1"
    if ($LASTEXITCODE -ne 0 -or ([string]$remote).Trim() -ne $sha) {
        ssh jump "rm -f '$RemoteReleases/lang/$name.tmp'" | Out-Null
        throw "SHA256 $name на сервере не совпал с локальным: $remote против $sha. Временный файл удалён."
    }

    ssh jump "chmod 644 '$RemoteReleases/lang/$name.tmp' && mv '$RemoteReleases/lang/$name.tmp' '$RemoteReleases/lang/$name'"
    if ($LASTEXITCODE -ne 0) { throw "Не удалось переименовать $name на сервере — ssh завершился с кодом $LASTEXITCODE." }
    return @("$CdnBase/releases/lang/$name", "$MirrorBase/releases/lang/$name")
}

function Test-PublicUrl {
    param([string]$Url)
    try {
        $response = Invoke-WebRequest -Uri $Url -Method Head -UseBasicParsing -TimeoutSec 30
        return $response.StatusCode -eq 200
    }
    catch { return $false }
}

function Set-Field {
    <# Добавляет или заменяет свойство, сохраняя порядок остальных. #>
    param($Object, [string]$Name, $Value)
    if ($Object.PSObject.Properties[$Name]) { $Object.$Name = $Value }
    else { $Object | Add-Member -NotePropertyName $Name -NotePropertyValue $Value }
}

# --- Разбор входных файлов ----------------------------------------------------

$clientVersion = $null
$launcherVersion = $null
$languagePackUrls = @()
if ($ClientZip) {
    $clientVersion = Get-ArtifactVersion -Path $ClientZip -Kind 'клиента' `
        -Pattern '^Ven4Tools-Client-(?<version>\d+\.\d+\.\d+)\.zip$'
}
if ($LauncherSetup) {
    $launcherVersion = Get-ArtifactVersion -Path $LauncherSetup -Kind 'лаунчера' `
        -Pattern '^Ven4Tools\.Setup-(?<version>\d+\.\d+\.\d+)\.exe$'
}

# --- Живой манифест как основа ------------------------------------------------

Write-Host "Чтение живого манифеста $CdnBase/version.json..."
$liveRaw = (Invoke-WebRequest "$CdnBase/version.json" -UseBasicParsing -TimeoutSec 30).Content
$manifest = $liveRaw | ConvertFrom-Json
if (-not $manifest.client -or -not $manifest.launcher) {
    throw 'Живой version.json не содержит блоков client/launcher — править такой манифест автоматически нельзя.'
}

# --- Клиент -------------------------------------------------------------------

if ($ClientZip) {
    $zipName = Split-Path -Leaf $ClientZip
    $previousVersion = [string]$manifest.client.version

    if ($previousVersion -and ([version]$clientVersion -lt [version]$previousVersion)) {
        throw "На CDN уже клиент $previousVersion — выкладка более старого $clientVersion отменена."
    }

    $manifestUrl = "$CdnBase/client-files/$clientVersion/client-manifest.json"
    $hasClientFiles = $false
    if (-not $SkipClientFilesCheck) {
        $hasClientFiles = (Test-PublicUrl $manifestUrl) -and (Test-PublicUrl "$manifestUrl.sig")
        if (-not $hasClientFiles) {
            throw "Манифест файлов клиента $clientVersion на CDN не найден ($manifestUrl). " +
                  'Сначала Tools\deploy-client-manifest.ps1, либо ключ -SkipClientFilesCheck (обновление полным архивом).'
        }
    }

    $sha = Publish-Artifact -Path $ClientZip
    if (-not $SkipLanguagePack) { $languagePackUrls += Publish-LanguagePack -ArtifactPath $ClientZip -Component 'client' -Version $clientVersion }

    # Публикуется только текущая сборка клиента (решение от 07.10.2026): прежняя
    # версия в список принимаемых архивов больше не переносится, а её файлы на
    # сервере убираются после публичной проверки — см. конец скрипта.
    Set-Field $manifest 'historicalClientArchives' @()

    Set-Field $manifest.client 'version' $clientVersion
    Set-Field $manifest.client 'zip_url' "$CdnBase/releases/$zipName"
    Set-Field $manifest.client 'zip_fallback' "$GitHubBase/v$clientVersion/$zipName"
    Set-Field $manifest.client 'zip_mirror_hosting' "$MirrorBase/releases/$zipName"
    Set-Field $manifest.client 'zip_sha256' $sha

    $deltaFields = [ordered]@{
        manifest_url              = $manifestUrl
        manifest_signature_url    = "$manifestUrl.sig"
        files_base_url            = "$CdnBase/client-files/$clientVersion/"
        files_base_mirror_hosting = "$MirrorBase/releases/client-files/$clientVersion/"
    }
    foreach ($field in $deltaFields.Keys) {
        if ($hasClientFiles) { Set-Field $manifest.client $field $deltaFields[$field] }
        elseif ($manifest.client.PSObject.Properties[$field]) { $manifest.client.PSObject.Properties.Remove($field) }
    }
}

# --- Лаунчер ------------------------------------------------------------------

if ($LauncherSetup) {
    $setupName = Split-Path -Leaf $LauncherSetup
    $previousLauncher = [string]$manifest.launcher.version
    if ($previousLauncher -and ([version]$launcherVersion -lt [version]$previousLauncher)) {
        throw "На CDN уже лаунчер $previousLauncher — выкладка более старого $launcherVersion отменена."
    }

    $sha = Publish-Artifact -Path $LauncherSetup
    if (-not $SkipLanguagePack) { $languagePackUrls += Publish-LanguagePack -ArtifactPath $LauncherSetup -Component 'launcher' -Version $launcherVersion }

    Set-Field $manifest.launcher 'version' $launcherVersion
    Set-Field $manifest.launcher 'setup_url' "$CdnBase/releases/$setupName"
    Set-Field $manifest.launcher 'setup_fallback' "$GitHubBase/launcher-v$launcherVersion/$setupName"
    Set-Field $manifest.launcher 'setup_mirror_hosting' "$MirrorBase/releases/$setupName"
    Set-Field $manifest.launcher 'setup_sha256' $sha
    if ($LauncherExe) {
        Set-Field $manifest.launcher 'installed_exe_sha256' (Get-FileHash -LiteralPath $LauncherExe -Algorithm SHA256).Hash.ToLowerInvariant()
    } elseif ($manifest.launcher.PSObject.Properties['installed_exe_sha256']) {
        $manifest.launcher.PSObject.Properties.Remove('installed_exe_sha256')
    }
}

Set-Field $manifest 'updated_at' ((Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ'))

# --- Публичная проверка -------------------------------------------------------
# До выкладки манифеста: файлы уже лежат на сервере под финальными именами. Раньше
# проверка шла после, и при недоступном файле (языковой пакет, путь на зеркале)
# подписанный манифест уже ссылался на него — прод оставался наполовину обновлённым.

$urls = @()
if ($ClientZip) { $urls += $manifest.client.zip_url, $manifest.client.zip_mirror_hosting }
if ($LauncherSetup) { $urls += $manifest.launcher.setup_url, $manifest.launcher.setup_mirror_hosting }
$urls += $languagePackUrls
$failed = @($urls | Where-Object { -not (Test-PublicUrl $_) })
if ($failed.Count -gt 0) {
    throw "Файлы недоступны публично, манифест НЕ выложен: $($failed -join ', ')"
}

# --- Запись, подпись и выкладка манифеста -------------------------------------

$json = $manifest | ConvertTo-Json -Depth 10
[System.IO.File]::WriteAllText(
    [System.IO.Path]::GetFullPath($VersionJsonPath), $json, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "Манифест собран: $VersionJsonPath"

& (Join-Path $PSScriptRoot 'deploy-version-manifest.ps1') -VersionJsonPath $VersionJsonPath
if ($LASTEXITCODE -ne 0) { throw "deploy-version-manifest.ps1 завершился с кодом $LASTEXITCODE." }

# --- Уборка прежней сборки клиента ---------------------------------------------
# Только после публичной проверки новой: до неё прежняя сборка — единственная рабочая.
# Версия подставляется в команду на сервере, поэтому принимается только вида X.Y.Z.
if ($ClientZip -and $previousVersion -and $previousVersion -ne $clientVersion -and $previousVersion -match '^\d+\.\d+\.\d+$') {
    $oldZip = "$RemoteReleases/Ven4Tools-Client-$previousVersion.zip"
    $oldFiles = "$RemoteClientFiles/$previousVersion"
    # Языковой пакет прежней сборки остаётся: уже установленный клиент этой версии
    # скачивает его при смене языка, а на GitHub пакет снимается вместе с архивом.
    ssh jump "rm -f '$oldZip' && rm -rf '$oldFiles'"
    if ($LASTEXITCODE -eq 0) {
        Write-Host "Прежняя сборка клиента $previousVersion убрана с сервера."
    } else {
        Write-Warning "Прежняя сборка клиента $previousVersion с сервера не убрана (ssh, код $LASTEXITCODE) — уберите вручную: $oldZip и $oldFiles"
    }
}

# --- Уборка прежнего установщика лаунчера --------------------------------------
# На тех же условиях, что и у клиента: после публичной проверки нового. Манифест
# версий ссылается только на текущий установщик, сайт берёт адрес из манифеста,
# а прежние версии остаются в релизах на GitHub.
if ($LauncherSetup -and $previousLauncher -and $previousLauncher -ne $launcherVersion -and $previousLauncher -match '^\d+\.\d+\.\d+$') {
    $oldSetup = "$RemoteReleases/Ven4Tools.Setup-$previousLauncher.exe"
    ssh jump "rm -f '$oldSetup'"
    if ($LASTEXITCODE -eq 0) {
        Write-Host "Прежний установщик лаунчера $previousLauncher убран с сервера."
    } else {
        Write-Warning "Прежний установщик лаунчера $previousLauncher с сервера не убран (ssh, код $LASTEXITCODE) — уберите вручную: $oldSetup"
    }
}

Write-Host ''
if ($ClientZip) { Write-Host "Клиент $clientVersion выложен: $($manifest.client.zip_url)" -ForegroundColor Green }
if ($LauncherSetup) { Write-Host "Лаунчер $launcherVersion выложен: $($manifest.launcher.setup_url)" -ForegroundColor Green }
Write-Host 'Запасной источник — GitHub: ассет релиза должен быть ТЕМ ЖЕ файлом (сверить SHA256 после gh release).' -ForegroundColor Yellow
if ($languagePackUrls.Count -gt 0) {
    Write-Host 'Языковой пакет (Ven4Tools-*-lang-en.json рядом с релизным файлом) приложите к тому же релизу на GitHub.' -ForegroundColor Yellow
}
