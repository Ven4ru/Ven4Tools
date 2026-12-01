using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Newtonsoft.Json;
using Ven4Tools.Helpers;
using Ven4Tools.Models;

namespace Ven4Tools.Services
{
    /// <summary>
    /// Экспорт и импорт локальной конфигурации одним zip-файлом.
    /// Замена облачной синхронизации после её удаления: пользователь сам
    /// переносит файл на новый ПК, данные не покидают устройство.
    /// </summary>
    public static class ProfileExportService
    {
        private static readonly string BaseDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Ven4Tools");

        // Белый список файлов конфигурации. При импорте принимаются только записи
        // архива с этими именами в корне — защита от path traversal и от подмены
        // служебных файлов (логи, app.log и т.п. не переносятся).
        private static readonly string[] AllowedFiles =
        {
            "profile.json",      // ProfileService: тема, язык, режим каталога, закреплённые
            "presets.json",      // PresetService: пользовательские пресеты
            "favorites.json",    // FavoritesService: избранное
            "settings.json",     // AppSettings: уведомления, таймауты
            "source_order.json", // SourceOrderService: порядок источников установки
        };

        // Эти файлы из архива на диск не копируются: содержимое разбирается и собирается
        // заново (SettingsImportFilter). apps.json к тому же защищён ключом учётной записи
        // Windows и на другом компьютере не открылся бы — в архив идёт обычным списком.
        private const string UserAppsEntry = "apps.json";
        private const string AlternativesEntry = "alternatives.json";
        private const string HiddenEntry = "hidden.json";
        private const string IgnoredUpdatesEntry = "ignored_updates.json";

        /// <summary>
        /// Настройки импортированы: каталог держит избранное, скрытые и источники в памяти и
        /// обязан перечитать их. Аргумент — добавленные программы.
        /// </summary>
        public static event Action<IReadOnlyList<AppInfo>>? Imported;

        /// <summary>Источники установки из архива — показываются человеку до переноса.</summary>
        public sealed class ImportedSources
        {
            public List<AppInfo> Apps { get; init; } = new();
            public Dictionary<string, AlternativeSource> Alternatives { get; init; } = new();
            /// <summary>Что не переносится и почему.</summary>
            public List<string> Rejected { get; init; } = new();

            public bool Any => Apps.Count > 0 || Alternatives.Count > 0;

            /// <summary>По строке на источник, с настоящими идентификаторами и адресами.</summary>
            public IEnumerable<string> Describe()
            {
                foreach (var app in Apps)
                    yield return $"{app.DisplayName} → {(string.IsNullOrEmpty(app.ChocoId) ? "winget: " + app.AlternativeId : "Chocolatey: " + app.ChocoId)}";
                foreach (var (id, source) in Alternatives)
                    yield return $"{id} → {string.Join(", ", new[] { source.WingetId != null ? "winget: " + source.WingetId : null, source.Url }.Where(s => s != null))}";
            }
        }

        // Максимальный размер одного файла при распаковке — защита от zip-бомбы
        private const long MaxEntrySize = 10 * 1024 * 1024;

        public sealed class OperationResult
        {
            public bool Success { get; init; }
            public int FilesProcessed { get; init; }
            public string Message { get; init; } = "";
        }

        /// <summary>
        /// Собирает существующие локальные файлы конфигурации в zip-архив по указанному пути.
        /// Запись атомарная: сначала во временный файл, затем перемещение.
        /// </summary>
        public static OperationResult Export(string zipPath)
        {
            string tmp = zipPath + "." + Path.GetRandomFileName() + ".tmp";
            try
            {
                var existing = new List<string>();
                foreach (var name in AllowedFiles)
                    if (File.Exists(Path.Combine(BaseDir, name)))
                        existing.Add(name);

                var userApps = new AppManager().GetAllApps()
                    .Where(a => a.IsUserAdded && SettingsImportFilter.IsTransferable(a)).ToList();
                foreach (var name in new[] { AlternativesEntry, HiddenEntry, IgnoredUpdatesEntry })
                    if (File.Exists(Path.Combine(BaseDir, name)))
                        existing.Add(name);

                if (existing.Count == 0 && userApps.Count == 0)
                    return new OperationResult
                    {
                        Success = false,
                        Message = "Нет данных для экспорта: локальные файлы настроек не найдены."
                    };

                using (var zipStream = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
                {
                    foreach (var name in existing)
                        archive.CreateEntryFromFile(Path.Combine(BaseDir, name), name,
                            CompressionLevel.Optimal);
                    if (userApps.Count > 0)
                    {
                        using var writer = new StreamWriter(
                            archive.CreateEntry(UserAppsEntry, CompressionLevel.Optimal).Open());
                        writer.Write(JsonConvert.SerializeObject(userApps, Formatting.Indented));
                    }
                }

                File.Move(tmp, zipPath, overwrite: true);
                return new OperationResult
                {
                    Success = true,
                    FilesProcessed = existing.Count + (userApps.Count > 0 ? 1 : 0),
                    Message = $"Экспортировано файлов: {existing.Count + (userApps.Count > 0 ? 1 : 0)} → {Path.GetFileName(zipPath)}"
                };
            }
            catch (Exception ex)
            {
                AppLogger.Write($"[ProfileExportService] Export: {ex.Message}");
                return new OperationResult
                {
                    Success = false,
                    Message = $"Ошибка экспорта: {ex.Message}"
                };
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        /// <summary>
        /// Источники установки из архива, прошедшие ту же проверку, что и ручной ввод.
        /// Ничего не меняет: список показывают человеку, и переносится ровно показанное.
        /// </summary>
        public static ImportedSources ReadSources(string zipPath)
        {
            var sources = new ImportedSources();
            try
            {
                using var archive = ZipFile.OpenRead(zipPath);
                if (ReadEntry(archive, UserAppsEntry) is { } apps)
                    ReadPart(UserAppsEntry, () =>
                    {
                        var catalog = CatalogLoaderService.State.Catalog;
                        if (catalog == null)
                        {
                            sources.Rejected.Add("Добавленные программы: каталог не загружен, сверить не с чем");
                            return;
                        }
                        sources.Apps.AddRange(SettingsImportFilter.UserApps(apps,
                            id => catalog.Apps.Any(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase)),
                            sources.Rejected));
                    });
                if (ReadEntry(archive, AlternativesEntry) is { } alternatives)
                    ReadPart(AlternativesEntry, () =>
                    {
                        foreach (var (id, source) in SettingsImportFilter.Alternatives(alternatives, sources.Rejected))
                            sources.Alternatives[id] = source;
                    });
            }
            catch (Exception ex)
            {
                // Негодный архив назовёт сам Import.
                AppLogger.Write($"[ProfileExportService] ReadSources: {ex.Message}");
            }

            if (sources.Apps.Count + sources.Alternatives.Count > SettingsImportFilter.MaxSources)
            {
                sources.Rejected.Add($"Источники установки: больше {SettingsImportFilter.MaxSources}, показать и проверить все нельзя");
                sources.Apps.Clear();
                sources.Alternatives.Clear();
            }
            return sources;

            void ReadPart(string name, Action read)
            {
                try { read(); }
                catch (JsonException ex) { sources.Rejected.Add($"{name}: {ex.Message}"); }
            }
        }

        /// <summary>Текст записи архива с тем же пределом распаковки; null — записи нет.</summary>
        private static string? ReadEntry(ZipArchive archive, string name)
        {
            var entry = archive.Entries.FirstOrDefault(
                e => string.Equals(e.FullName, name, StringComparison.OrdinalIgnoreCase));
            if (entry == null) return null;

            using var src = entry.Open();
            using var buffer = new MemoryStream();
            CopyLimited(src, buffer);
            buffer.Position = 0;
            using var reader = new StreamReader(buffer);
            return reader.ReadToEnd();
        }

        // Лимит проверяется по фактически распакованным байтам: entry.Length — лишь
        // заявленный размер из метаданных архива, он не проверяется при декомпрессии, и
        // zip-бомба может объявить малый размер, а распаковать гигабайты.
        private static void CopyLimited(Stream src, Stream dst)
        {
            var buffer = new byte[16 * 1024];
            long total = 0;
            int read;
            while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > MaxEntrySize)
                    throw new InvalidDataException("запись слишком велика, распаковка прервана");
                dst.Write(buffer, 0, read);
            }
        }

        /// <summary>
        /// Распаковывает архив и заменяет локальные файлы конфигурации.
        /// Каждый файл заменяется атомарно и независимо (best-effort):
        /// повреждённая или лишняя запись не прерывает импорт остальных.
        /// После замены перечитывает состояние сервисов и уведомляет подписчиков.
        /// </summary>
        /// <param name="sources">
        /// Источники установки, с переносом которых человек согласился (<see cref="ReadSources"/>);
        /// null — не переносить. Добавляются к уже имеющимся, свои программы не стираются.
        /// </param>
        public static OperationResult Import(string zipPath, ImportedSources? sources = null)
        {
            int replaced = 0, errors = 0;
            try
            {
                Directory.CreateDirectory(BaseDir);

                // Импорт — единственный путь, где в каталог настроек попадает
                // содержимое, полностью заданное посторонним файлом (архив принесён
                // пользователем откуда угодно). Клиент при этом работает elevated, а
                // сам каталог доступен на запись обычному процессу того же
                // пользователя: подменив его junction'ом, тот перенаправил бы запись
                // в защищённое место. Здесь распаковка идёт напрямую (нужен
                // потоковый лимит на размер записи), минуя FileHelper с его
                // проверкой, — поэтому проверяем тем же PathHelper явно.
                if (PathHelper.IsReparsePoint(BaseDir))
                {
                    AppLogger.Write("[ProfileExportService] Import: каталог настроек подменён ссылкой, импорт отменён");
                    return new OperationResult
                    {
                        Success = false,
                        Message = "Импорт отменён: каталог настроек подменён ссылкой."
                    };
                }

                using (var archive = ZipFile.OpenRead(zipPath))
                {
                    foreach (var entry in archive.Entries)
                    {
                        // Принимаем только записи из белого списка в корне архива
                        bool allowed = false;
                        foreach (var name in AllowedFiles)
                            if (string.Equals(entry.FullName, name, StringComparison.OrdinalIgnoreCase))
                            { allowed = true; break; }
                        if (!allowed) continue;

                        var target = Path.Combine(BaseDir, entry.Name);
                        var tmp = target + "." + Path.GetRandomFileName() + ".tmp";
                        try
                        {
                            using (var src = entry.Open())
                            using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                                CopyLimited(src, dst);
                            File.Move(tmp, target, overwrite: true);
                            replaced++;
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Write($"[ProfileExportService] Import {entry.FullName}: {ex.Message}");
                            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                            errors++;
                        }
                    }

                    ImportRebuilt(archive, HiddenEntry, json => SettingsImportFilter.Hidden(json), ref replaced, ref errors);
                    ImportRebuilt(archive, IgnoredUpdatesEntry, json => SettingsImportFilter.IgnoredUpdates(json), ref replaced, ref errors);
                }
            }
            catch (InvalidDataException)
            {
                return new OperationResult
                {
                    Success = false,
                    Message = "Файл повреждён или не является архивом настроек Ven4Tools."
                };
            }
            catch (Exception ex)
            {
                AppLogger.Write($"[ProfileExportService] Import: {ex.Message}");
                return new OperationResult
                {
                    Success = false,
                    Message = $"Ошибка импорта: {ex.Message}"
                };
            }

            int added = sources == null ? 0 : AddSources(sources);

            if (replaced == 0 && added == 0)
                return new OperationResult
                {
                    Success = false,
                    Message = errors > 0
                        ? "Импорт не выполнен: файлы в архиве не удалось прочитать."
                        : "В архиве не найдено файлов настроек Ven4Tools."
                };

            // Перечитываем состояние сервисов, чтобы каталог, пресеты и закреплённые
            // обновились без перезапуска.
            try
            {
                ProfileService.Reload();
                AppSettings.NotifyChanged();
                SourceOrderService.Reload();
                PresetService.NotifyReplaced();
                PinnedAppsService.NotifyReplaced();
                Imported?.Invoke(sources?.Apps ?? new List<AppInfo>());
            }
            catch (Exception ex)
            {
                AppLogger.Write($"[ProfileExportService] Import (обновление сервисов): {ex.Message}");
            }

            return new OperationResult
            {
                Success = true,
                FilesProcessed = replaced,
                Message = (errors > 0
                    ? $"Импортировано файлов: {replaced}, с ошибками: {errors}"
                    : $"Импортировано файлов: {replaced}")
                    + (added > 0 ? Environment.NewLine + $"Источников установки: {added}" : "")
            };
        }

        private static void ImportRebuilt<T>(
            ZipArchive archive, string name, Func<string, T> rebuild, ref int replaced, ref int errors)
        {
            try
            {
                if (ReadEntry(archive, name) is not { } json) return;
                FileHelper.WriteAllTextAtomic(Path.Combine(BaseDir, name),
                    JsonConvert.SerializeObject(rebuild(json), Formatting.Indented));
                replaced++;
            }
            catch (Exception ex)
            {
                AppLogger.Write($"[ProfileExportService] Import {name}: {ex.Message}");
                errors++;
            }
        }

        private static int AddSources(ImportedSources sources)
        {
            int added = 0;
            try
            {
                var manager = new AppManager();
                foreach (var app in sources.Apps)
                {
                    if (manager.GetAppById(app.Id) != null) continue;
                    manager.AddUserApp(app);
                    added++;
                }
                foreach (var (id, source) in sources.Alternatives)
                {
                    if (source.WingetId != null) manager.SaveAlternativeSource(id, source.WingetId, null);
                    if (source.Url != null) manager.SaveAlternativeSource(id, null, source.Url);
                    added++;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Write($"[ProfileExportService] Import (источники): {ex.Message}");
            }
            return added;
        }
    }
}
