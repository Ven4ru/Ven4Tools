using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Ven4Tools.Helpers;
using CatalogApp = Ven4Tools.Models.App;

namespace Ven4Tools.Services
{
    public static class OfflineService
    {
        private const string CacheFolderName = "Ven4ToolsCache";
        private const string CacheMarkerName = ".ven4tools-cache";
        private const string CacheMarkerContent = "Ven4Tools offline cache v1";

        // Офлайн-режим только на этот сеанс: клиент запущен из переносного набора
        // (--offline-cache или файл ответа с offlineCache). В профиль не записывается —
        // на чужом компьютере набор не должен оставлять клиент в офлайн-режиме навсегда.
        private static string? _sessionCacheBase;

        /// <summary>Включает офлайн-режим на этот сеанс с кэшем в указанной папке.</summary>
        public static void UseSessionCache(string cacheBasePath) =>
            _sessionCacheBase = Path.GetFullPath(cacheBasePath);

        public static bool IsSessionOffline => _sessionCacheBase != null;

        public static bool IsOffline => _sessionCacheBase != null || ProfileService.Current.OfflineMode;

        public static string CacheBasePath
        {
            get
            {
                if (_sessionCacheBase != null) return _sessionCacheBase;
                var custom = ProfileService.Current.OfflineCachePath;
                return !string.IsNullOrWhiteSpace(custom)
                    ? custom
                    : Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "Ven4Tools");
            }
        }

        public static string CachePath => Path.Combine(CacheBasePath, CacheFolderName);

        // ── Cache queries ─────────────────────────────────────────────────────────

        public static bool HasCachedInstaller(string appId)
        {
            try { return ResolveCachedInstaller(appId) != null; }
            catch { return false; }
        }

        public static string? GetCachedInstallerPath(string appId)
        {
            try { return ResolveCachedInstaller(appId); }
            catch { return null; }
        }

        // Точное сопоставление имени с перебором известных расширений вместо
        // DOS-wildcard «{id}.*»: паттерн «Foo.*» совпадал бы и с «Foo.Bar.exe»,
        // когда один Id — точечный префикс другого (Microsoft.Edge vs
        // Microsoft.Edge.Dev), и мог привести к удалению чужого кэша при
        // несовпадении хэша.
        private static readonly string[] _installerExtensions = { ".exe", ".msi" };

        private static string? ResolveCachedInstaller(string appId)
        {
            var dir = CachePath;
            if (!Directory.Exists(dir)) return null;
            string baseName = SanitizeId(appId);
            foreach (var ext in _installerExtensions)
            {
                var path = Path.Combine(dir, baseName + ext);
                if (File.Exists(path)) return path;
            }
            return null;
        }

        public static long GetCachedInstallerSizeMB(string appId)
        {
            var path = GetCachedInstallerPath(appId);
            if (path == null) return 0;
            try { return new FileInfo(path).Length / (1024 * 1024); }
            catch { return 0; }
        }

        public static (int count, long sizeMB) GetCacheStats()
        {
            try
            {
                var dir = CachePath;
                if (!Directory.Exists(dir)) return (0, 0);
                var files = GetCachePayloadFiles(dir);
                long size = files.Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
                return (files.Length, size / (1024 * 1024));
            }
            catch { return (0, 0); }
        }

        /// <returns>true — кэш действительно пуст; false — папка чужая или часть файлов не удалилась.</returns>
        public static bool ClearCache()
        {
            try
            {
                var dir = CachePath;
                if (!Directory.Exists(dir)) return true;
                if (!HasValidMarker(dir))
                {
                    AppLogger.Write($"[OfflineService] Очистка отменена: папка не является кэшем Ven4Tools: {dir}");
                    return false;
                }
                bool all = true;
                foreach (var file in GetCachePayloadFiles(dir))
                    try { File.Delete(file); } catch { all = false; }
                return all;
            }
            catch (Exception ex)
            {
                AppLogger.Write($"[OfflineService] Очистка офлайн-кэша: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Создаёт каталог офлайн-кэша и проверяет, что ни он, ни базовый каталог не
        /// подменены reparse point'ом — тот же guard, что уже стоит у FileHelper,
        /// AppLogger, журнала установки и импорта настроек. Сюда он не доехал, хотя
        /// путь тот же по строению: кэш лежит в %LocalAppData%\Ven4Tools (дерево,
        /// доступное на запись обычному процессу того же пользователя), а клиент
        /// работает elevated — подменив каталог junction'ом, непривилегированный
        /// процесс перенаправил бы туда elevated-запись установщика. В отличие от
        /// текстовых настроек здесь пишется исполняемый файл фиксированного,
        /// предсказуемого имени, поэтому пропуск guard'а тут опаснее, а не безобиднее.
        /// Бросает IOException — вызывающий уже обязан переживать ошибки записи.
        /// </summary>
        public static void EnsureCacheDir()
        {
            var dir = CachePath;
            Directory.CreateDirectory(dir);
            EnsureCacheNotRedirected(dir);
            var marker = Path.Combine(dir, CacheMarkerName);
            if (!File.Exists(marker))
                File.WriteAllText(marker, CacheMarkerContent);
        }

        private static void EnsureCacheNotRedirected(string dir)
        {
            if (PathHelper.IsReparsePoint(CacheBasePath))
                throw new IOException($"Базовый каталог кэша подменён ссылкой, запись отменена: {CacheBasePath}");
            if (PathHelper.IsReparsePoint(dir))
                throw new IOException($"Каталог офлайн-кэша подменён ссылкой, запись отменена: {dir}");
        }

        // ── Downloading ───────────────────────────────────────────────────────────

        public static async Task<bool> CacheInstallerDirectAsync(
            CatalogApp app, HttpClient http,
            IProgress<(string status, int pct)>? progress,
            CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(app.DownloadUrl)) return false;
            if (!DownloadValidator.ValidateUrl(app.DownloadUrl)) return false;
            if (!HashHelper.HasExpectedHash(app.Sha256)) return false;

            EnsureCacheDir();
            string ext  = app.DownloadUrl.Contains(".msi", StringComparison.OrdinalIgnoreCase) ? ".msi" : ".exe";
            string dest = Path.Combine(CachePath, SanitizeId(app.Id) + ext);
            string partial = dest + ".partial";

            // Имена dest/partial выводятся из Id приложения, то есть предсказуемы —
            // сам файл тоже проверяем непосредственно перед записью, а не только каталог.
            if (PathHelper.IsReparsePoint(dest) || PathHelper.IsReparsePoint(partial))
            {
                AppLogger.Write($"[OfflineService] Кэширование «{app.Name}» отменено: файл кэша подменён ссылкой");
                progress?.Report(($"❌ {app.Name}: файл кэша подменён ссылкой", 0));
                return false;
            }

            progress?.Report(($"⬇️ {app.Name}...", 0));
            try
            {
                // Таймаут 30 секунд только на соединение и заголовки: вызывающий передаёт
                // общий HttpClient с большим (SystemTab.Cache — 15 минут) таймаутом, чтобы
                // не рвать длинные загрузки, и без отдельного ограничения фаза заголовков
                // наследовала бы его целиком. Тело ниже ограничено sliding-таймаутом
                // простоя. Тот же приём уже был у InstallationService.DirectDownload —
                // сюда доехала только вторая половина пары.
                using var headersCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                headersCts.CancelAfter(TimeSpan.FromSeconds(30));
                using var resp = await http.GetAsync(app.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, headersCts.Token);
                resp.EnsureSuccessStatusCode();
                if (!DownloadValidator.ValidateAfterRedirect(resp))
                    throw new InvalidOperationException("Редирект загрузки ведёт не на HTTPS");
                var total = resp.Content.Headers.ContentLength ?? -1L;
                var read  = 0L;
                var buf   = new byte[81920];

                // Удаление + CreateNew вместо FileMode.Create: жёсткая ссылка — не reparse
                // point, проверка выше её не видит, а Create открыл бы и обрезал её цель
                // (elevated-перезапись произвольного файла через заранее подложенный
                // «{id}.exe.partial»). File.Delete убирает саму ссылку, не цель; если
                // файл успели подложить заново между удалением и созданием, CreateNew
                // упадёт, и кэширование просто не состоится.
                File.Delete(partial);
                await using var fs = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, true);
                await using var stream = await resp.Content.ReadAsStreamAsync(token);
                // Sliding-таймаут простоя между чтениями — ResponseHeadersRead не покрывает
                // HttpClient.Timeout на потоковое чтение тела; без этого зависший/крайне
                // медленный сервер вешал бы офлайн-кэширование до ручной отмены (см. тот же
                // фикс в InstallationService/FallbackDownloader).
                using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                idleCts.CancelAfter(TimeSpan.FromSeconds(60));
                int bytes;
                while ((bytes = await stream.ReadAsync(buf.AsMemory(), idleCts.Token)) > 0)
                {
                    idleCts.CancelAfter(TimeSpan.FromSeconds(60));
                    await fs.WriteAsync(buf.AsMemory(0, bytes), token);
                    read += bytes;
                    if (total > 0)
                    {
                        int pct = (int)((double)read / total * 100);
                        progress?.Report(($"⬇️ {app.Name}: {pct}%", pct));
                    }
                }
                await fs.FlushAsync(token);
                await fs.DisposeAsync();

                if (!await HashHelper.VerifyHashAsync(partial, app.Sha256!))
                {
                    progress?.Report(($"❌ {app.Name}: SHA256 не совпадает — файл повреждён", 100));
                    try { File.Delete(partial); } catch { }
                    return false;
                }

                File.Move(partial, dest, true);
                progress?.Report(($"✅ {app.Name}", 100));
                return true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Отмена вызывающей стороной — пробрасываем. Idle-таймаут (не token)
                // падает в общий catch ниже и трактуется как обычный сбой источника.
                try { if (File.Exists(partial)) File.Delete(partial); } catch { }
                throw;
            }
            catch (Exception ex)
            {
                AppLogger.Write($"[OfflineService] Кэширование установщика «{app.Name}» (прямая ссылка): {ex.Message}");
                progress?.Report(($"❌ {app.Name}: {ex.Message}", 0));
                try { if (File.Exists(partial)) File.Delete(partial); } catch { }
                return false;
            }
        }

        private static bool HasValidMarker(string dir)
        {
            try
            {
                var marker = Path.Combine(dir, CacheMarkerName);
                return File.Exists(marker) &&
                       File.ReadAllText(marker).Equals(CacheMarkerContent, StringComparison.Ordinal);
            }
            catch { return false; }
        }

        private static string[] GetCachePayloadFiles(string dir) =>
            Directory.GetFiles(dir)
                .Where(f =>
                {
                    var ext = Path.GetExtension(f);
                    return ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                           ext.Equals(".msi", StringComparison.OrdinalIgnoreCase) ||
                           ext.Equals(".yaml", StringComparison.OrdinalIgnoreCase) ||
                           ext.Equals(".partial", StringComparison.OrdinalIgnoreCase);
                })
                .ToArray();

        private static string SanitizeId(string id) => PathHelper.SanitizeFileNameComponent(id);
    }
}
