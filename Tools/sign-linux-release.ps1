<#
.SYNOPSIS
Подписывает SHA256SUMS выпуска Linux-версии (linux-v*) ключом обновлений: рядом появляется SHA256SUMS.sig.

.DESCRIPTION
Автообновление Ven4Tools для Linux принимает выпуск только с подписанным списком сумм
(linux/Ven4Tools.Linux/Services/LinuxReleaseLogic.cs). Ключ — тот же, что у version.json
лаунчера, префикс домена свой (Ven4Tools.LinuxRelease.v1). Запускать после
linux/packaging/build-packages.sh, до загрузки файлов в выпуск. SHA256SUMS после подписи не менять.

.EXAMPLE
.\Tools\sign-linux-release.ps1 -SumsPath D:\out\linux-7.3.0\SHA256SUMS
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$SumsPath,

    [string]$PrivateKeyPath = "$env:USERPROFILE\.ven4tools\update-manifest-signing-private.pem",
    [string]$PublicKeyPath = "",
    [string]$SignerDll = ""
)

$ErrorActionPreference = "Stop"

# Windows PowerShell 5.1 не раскрывает $PSScriptRoot в значениях по умолчанию рядом с Mandatory-параметрами
if (-not $PublicKeyPath) { $PublicKeyPath = Join-Path $PSScriptRoot "UpdateManifestSigner\update-manifest-signing-public.pem" }
if (-not $SignerDll) { $SignerDll = Join-Path $PSScriptRoot "LinuxReleaseSigner\bin\Release\net10.0\LinuxReleaseSigner.dll" }

if (-not (Test-Path $SumsPath)) { throw "Не найден $SumsPath" }
if (-not (Test-Path $PrivateKeyPath)) {
    throw "Не найден приватный ключ обновлений: $PrivateKeyPath. Ключ не хранится в репозитории."
}
if (-not (Test-Path $SignerDll)) {
    Write-Host "LinuxReleaseSigner не собран — собираю..."
    dotnet build (Join-Path $PSScriptRoot "LinuxReleaseSigner\LinuxReleaseSigner.csproj") -c Release --nologo | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "LinuxReleaseSigner не собрался." }
}

dotnet $SignerDll sign $SumsPath $PrivateKeyPath
if ($LASTEXITCODE -ne 0) { throw "Подпись не создана." }

dotnet $SignerDll verify $SumsPath "$SumsPath.sig" $PublicKeyPath
if ($LASTEXITCODE -ne 0) { throw "Подпись не прошла проверку публичным ключом." }

Write-Host "Готово: $SumsPath.sig — загрузите его в выпуск вместе с SHA256SUMS и пакетами."
