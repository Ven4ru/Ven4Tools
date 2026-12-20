// Сервис получения информации о версиях и ссылок на загрузку с CDN.
// CDN — основной источник, GitHub — резервный.
using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Ven4Tools.Launcher.Models;

namespace Ven4Tools.Launcher.Services
{
    public class CdnService : IDisposable
    {
        private readonly string _versionUrl;
        private readonly string _versionSignatureUrl;
        private readonly ManifestSequenceGuard _sequenceGuard;

        // Короткий таймаут для перехода к следующему источнику.
        private const int TimeoutSeconds = 5;

        // Единый HttpClient на весь процесс: пересоздание экземпляра в каждом
        // CdnService приводит к утечке сокетов (socket exhaustion). Заголовки и
        // таймаут задаются один раз — как в GitHubService и NotificationService.
        private static readonly HttpClient _httpClient = CreateClient();

        // Последний известный IP CDN из подписанного version.json (top-level cdn_ip).
        // Кэш на весь процесс: следующая IP-pinned попытка использует актуальный адрес,
        // а не только захардкоженный FallbackCdnIp. Заполняется при успешном разборе
        // манифеста; сидируется из настроек при старте (SeedLastKnownCdnIp).
        private static volatile string? _lastKnownCdnIp;

        /// <summary>Последний известный IP CDN (или null, если ещё не получен).</summary>
        public static string? LastKnownCdnIp => _lastKnownCdnIp;

        /// <summary>
        /// Заполнить кэш IP из сохранённых настроек при старте лаунчера — чтобы уже
        /// первая IP-pinned попытка (если домен заблокирован по DNS) шла на актуальный
        /// адрес прошлого запуска, а не только на захардкоженный FallbackCdnIp.
        /// </summary>
        public static void SeedLastKnownCdnIp(string? ip)
        {
            if (IsValidIp(ip)) _lastKnownCdnIp = ip;
        }

        private static HttpClient CreateClient()
        {
            return LauncherHttp.CreateClient(TimeSpan.FromSeconds(TimeoutSeconds));
        }

        // Куда сообщать причину отказа. Раньше её не было вовсе: и сетевая ошибка, и
        // отклонённая подпись возвращали null, а вызывающий код писал в журнал одно и
        // то же «CDN недоступен». Именно это скрыло реальный дефект — манифест
        // скачивался за 100 мс, но не проходил проверку подписи из-за BOM
        // (см. BoundedHttpText), и понять это по журналу было нельзя.
        private readonly Action<string>? _log;

        /// <param name="log">Куда сообщать причину отказа.</param>
        /// <param name="manifestUrl">Адрес манифеста; по умолчанию — манифест клиента
        /// (<see cref="LauncherEdition.ClientManifestUrl"/>). Проверка обновления самого
        /// лаунчера передаёт <see cref="LauncherEdition.LauncherManifestUrl"/>.</param>
        public CdnService(Action<string>? log = null, string? manifestUrl = null)
        {
            _log = log;
            _versionUrl = manifestUrl ?? LauncherEdition.ClientManifestUrl;
            _versionSignatureUrl = _versionUrl + ".sig";
            _sequenceGuard = ManifestSequenceGuard.ForManifest(_versionUrl);
        }

        /// <summary>
        /// Запрашивает version.json с CDN, затем с GitVerse. Возвращает null при любой ошибке
        /// (CDN недоступен, таймаут, битый JSON) — это сигнал для тихого fallback на GitHub.
        ///
        /// Устойчивость к сбоям DNS: если обычный (DNS) запрос падает
        /// именно из-за резолвинга имени (у части провайдеров имя не резолвится, хотя IP доступен) —
        /// повторяем попытку через IP-pinning (IpPinnedHttpClientFactory) на последний
        /// известный cdn_ip (иначе FallbackCdnIp), минуя DNS. TLS/SNI/проверка
        /// сертификата при этом остаются штатными — см. IpPinnedHttpClientFactory.
        ///
        /// Fail-closed по подписи: version.json — единственный источник и для URL
        /// загрузки, и для его же SHA256, поэтому компрометация CDN без проверки
        /// подписи означала бы, что оба контроля целостности подделываются
        /// одновременно (HIGH-находка аудита 2026-07-13). Манифест без валидной
        /// ECDSA-подписи (version.json.sig) отклоняется так же, как недоступный
        /// CDN — вызывающий код тихо переключается на GitHub, который не зависит
        /// от возможно скомпрометированного CDN.
        /// </summary>
        public async Task<CdnVersionInfo?> GetVersionInfoAsync(CancellationToken token = default)
        {
            var primary = await GetCdnInfoAsync(token);
            if (primary != null || token.IsCancellationRequested) return primary;
            try
            {
                // На зеркале лежат исходные байты version.json и подписи. Используем тот же
                // счётчик версий и ту же редакцию, что на CDN, без отдельной шкалы доверия.
                string mirror = GitVerseMirror.ManifestFor(_versionUrl);
                var (info, _) = await FetchAndVerifyAsync(_httpClient, mirror, mirror + ".sig", _sequenceGuard, token);
                if (info != null)
                {
                    CacheCdnIp(info.CdnIp);
                    ApplyFlags(info);
                    LauncherLog.Write("GitVerse: version.json");
                }
                return info;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
                or System.IO.IOException or JsonException or InvalidOperationException)
            {
                return null;
            }
        }

        private async Task<CdnVersionInfo?> GetCdnInfoAsync(CancellationToken token)
        {
            // Первая попытка — обычный DNS-путь.
            try
            {
                var (info, staleReason) = await FetchAndVerifyAsync(_httpClient, _versionUrl, _versionSignatureUrl, _sequenceGuard, token);
                CacheCdnIp(info?.CdnIp);
                ApplyFlags(info);
                if (info == null)
                    _log?.Invoke(staleReason != null
                        ? $"манифест CDN отклонён: {staleReason}"
                        : "подпись манифеста CDN не подтверждена (version.json.sig)");
                return info;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _log?.Invoke("запрос к CDN отменён");
                return null;
            }
            catch (OperationCanceledException)
            {
                // Таймаут. Частая причина — медленный ответ DNS (первый запрос после
                // включения сети, «холодный» кэш): имя разрешается дольше, чем отведено на
                // весь запрос. Раньше это был окончательный отказ, и без GitHub лаунчер
                // оставался вовсе без сведений о версиях. Теперь — та же попытка по
                // прямому IP, что и при отказе DNS: она имя не разрешает.
                _log?.Invoke("истёк таймаут запроса к CDN — повтор по прямому IP");
            }
            catch (Exception ex)
            {
                // Не ошибка резолвинга DNS — дальше пробуем GitVerse.
                if (!IsDnsResolutionFailure(ex))
                {
                    _log?.Invoke($"{ex.GetType().Name}: {ex.Message}");
                    return null;
                }
            }

            // Сюда попадаем при отказе или таймауте на пути через DNS домена
            // cdn.ven4tools.ru: повторяем через прямой IP без DNS-запроса.
            try
            {
                string ip = _lastKnownCdnIp ?? IpPinnedHttpClientFactory.FallbackCdnIp;
                var pinned = IpPinnedHttpClientFactory.GetOrCreate(ip, TimeSpan.FromSeconds(TimeoutSeconds));
                var (info, staleReason) = await FetchAndVerifyAsync(pinned, _versionUrl, _versionSignatureUrl, _sequenceGuard, token);
                CacheCdnIp(info?.CdnIp);
                ApplyFlags(info);
                if (info == null)
                    _log?.Invoke(staleReason != null
                        ? $"по прямому IP {ip} манифест отклонён: {staleReason}"
                        : $"по прямому IP {ip} подпись манифеста не подтверждена");
                return info;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"обход по прямому IP не удался — {ex.GetType().Name}: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Скачивает version.json + подпись указанным клиентом и проверяет ECDSA.
        /// Возвращает распарсенный манифест или null, если подпись невалидна либо
        /// манифест старее уже принятого (тогда StaleReason — причина).
        /// Сетевые ошибки ПРОБРАСЫВАЮТСЯ — вызывающий решает про IP-fallback.
        /// </summary>
        private static async Task<(CdnVersionInfo? Info, string? StaleReason)> FetchAndVerifyAsync(
            HttpClient client, string url, string signatureUrl, ManifestSequenceGuard guard, CancellationToken token)
        {
            string json = await BoundedHttpText.GetStringAsync(client, url, token);
            string signature = await BoundedHttpText.GetStringAsync(client, signatureUrl, token);
            var info = AcceptFresh(ParseVerified(json, signature), ManifestEdition.ExpectedFor(url),
                guard, out string? staleReason);
            if (info != null) LauncherProxy.ApplyManifestFlags(info.LauncherFlags);
            return (info, staleReason);
        }

        /// <summary>
        /// Повтор старого подписанного манифеста отвергается так же, как неподписанный:
        /// ни одно его поле (флаги, cdn_ip, списки отзыва) не доходит до вызывающего
        /// кода. Вызывается только для манифеста с уже подтверждённой подписью —
        /// иначе подделка с огромным номером заблокировала бы настоящие манифесты.
        /// Покрыто unit-тестами.
        /// </summary>
        internal static CdnVersionInfo? AcceptFresh(
            CdnVersionInfo? verified, ManifestSequenceGuard guard, out string? staleReason) =>
            AcceptFresh(verified, ManifestEdition.Regular, guard, out staleReason);

        /// <param name="expectedEdition">Редакция, которую ждёт адрес манифеста (<see cref="ManifestEdition.ExpectedFor"/>).
        /// Манифест чужой редакции отвергается ДО учёта номера выпуска: иначе обычный манифест,
        /// по ошибке выкладки оказавшийся в /legacy/, поднял бы номер и заблокировал настоящий.</param>
        internal static CdnVersionInfo? AcceptFresh(
            CdnVersionInfo? verified, string expectedEdition, ManifestSequenceGuard guard, out string? staleReason)
        {
            staleReason = null;
            if (verified == null) return null;
            if (!ManifestEdition.Matches(verified.Edition, expectedEdition))
            {
                staleReason = $"манифест другой редакции ({ManifestEdition.Of(verified.Edition)}, ожидалась {expectedEdition})";
                return null;
            }
            return guard.TryAccept(verified.ManifestSeq, out staleReason) ? verified : null;
        }

        /// <summary>
        /// Разбор version.json — только после проверки его ECDSA-подписи. Без
        /// подтверждённой подписи возвращает null и текст манифеста не разбирает
        /// вовсе: ни одно поле неподписанного манифеста не должно дойти до
        /// вызывающего кода. Единственное место, где текст version.json становится
        /// <see cref="CdnVersionInfo"/>. Чистая функция без сети — покрыта unit-тестами.
        /// </summary>
        internal static CdnVersionInfo? ParseVerified(string json, string? signature)
        {
            if (!UpdateManifestVerifier.Verify(json, signature))
                return null;
            return JsonSerializer.Deserialize<CdnVersionInfo>(json);
        }

        /// <summary>
        /// Ошибка резолвинга DNS-имени: в .NET 8 это HttpRequestException с
        /// HttpRequestError.NameResolutionError, а в обёрнутом виде — SocketException
        /// с HostNotFound/TryAgain/NoData. Проверяем оба пути.
        /// Чистая функция без сети — покрыта unit-тестами.
        /// </summary>
        internal static bool IsDnsResolutionFailure(Exception ex)
        {
            if (ex is HttpRequestException httpEx &&
                httpEx.HttpRequestError == HttpRequestError.NameResolutionError)
                return true;

            for (Exception? cur = ex; cur != null; cur = cur.InnerException)
            {
                if (cur is SocketException se &&
                    (se.SocketErrorCode == SocketError.HostNotFound ||
                     se.SocketErrorCode == SocketError.TryAgain ||
                     se.SocketErrorCode == SocketError.NoData))
                    return true;
            }
            return false;
        }

        private static void CacheCdnIp(string? ip)
        {
            if (IsValidIp(ip)) _lastKnownCdnIp = ip;
        }

        // Флаги поведения — только из манифеста с подтверждённой подписью: null здесь
        // означает «манифест не получен или подпись не сошлась», и тогда действующие
        // значения не трогаем (а не сбрасываем на умолчания).
        private static void ApplyFlags(CdnVersionInfo? info)
        {
            if (info != null) LauncherFeatureFlags.Apply(info.LauncherFlags);
        }

        private static bool IsValidIp(string? ip) =>
            !string.IsNullOrWhiteSpace(ip) && IPAddress.TryParse(ip, out _);

        public void Dispose()
        {
            // HttpClient — статический singleton, разделяется между всеми
            // экземплярами и живёт весь процесс. Здесь его не освобождаем.
        }
    }
}
