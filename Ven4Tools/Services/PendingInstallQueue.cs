using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Ven4Tools.Helpers;

namespace Ven4Tools.Services
{
    /// <summary>
    /// Очередь установки, переживающая перезагрузку.
    ///
    /// Перед началом пачки её состав записывается в файл; каждое установленное
    /// приложение из файла вычёркивается, а после окончания пачки файл удаляется.
    /// Остаться он может только в одном случае — если клиент не дошёл до конца:
    /// компьютер перезагрузили (сам установщик или пользователь), клиент закрыли или он
    /// упал. При следующем запуске клиент спрашивает, продолжать ли, и по согласию
    /// ставит оставшееся.
    ///
    /// Сам после перезагрузки клиент не запускается: он работает с правами
    /// администратора, и автозапуск означал бы запрос UAC сразу при входе в систему.
    /// </summary>
    public sealed class PendingInstallQueue
    {
        /// <summary>Очередь старше этого срока не предлагается: человек о ней уже не помнит.</summary>
        public static readonly TimeSpan MaxAge = TimeSpan.FromDays(14);

        public static PendingInstallQueue Default { get; } = new(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Ven4Tools", "pending_install.json"));

        public sealed record Pending(IReadOnlyList<string> AppIds, string? InstallDrive, DateTime StartedUtc)
        {
            /// <summary>Выбранные версии по Id; программы с «Последней» сюда не входят.</summary>
            public IReadOnlyDictionary<string, string> Versions { get; init; } = new Dictionary<string, string>();
        }

        private Pending? _loaded;

        private readonly string _path;
        private readonly object _gate = new();

        public PendingInstallQueue(string path) => _path = path;

        /// <summary>Начало пачки: что предстоит установить.</summary>
        /// <param name="versions">Выбранные версии по Id: без них продолжение поставило бы последние.</param>
        public void Begin(IEnumerable<string> appIds, string? installDrive, IReadOnlyDictionary<string, string>? versions = null)
        {
            lock (_gate)
            {
                Write(new FileModel
                {
                    AppIds = appIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    InstallDrive = installDrive,
                    StartedUtc = DateTime.UtcNow,
                    Versions = versions is { Count: > 0 } ? new Dictionary<string, string>(versions) : null
                });
            }
        }

        /// <summary>Приложение установлено — из очереди оно уходит.</summary>
        public void MarkDone(string appId)
        {
            lock (_gate)
            {
                var model = Read();
                if (model == null) return;
                model.AppIds.RemoveAll(id => string.Equals(id, appId, StringComparison.OrdinalIgnoreCase));
                if (model.AppIds.Count == 0) Delete();
                else Write(model);
            }
        }

        /// <summary>Пачка дошла до конца (или её отменили) — продолжать нечего.</summary>
        public void Clear()
        {
            lock (_gate) Delete();
        }

        /// <summary>
        /// Незавершённая очередь прошлого запуска; null, если её нет, она пуста,
        /// устарела или файл не читается (испорченный файл заодно убирается).
        /// </summary>
        public Pending? Load(DateTime nowUtc) => ReadPending(nowUtc, remember: true);

        // Перерисовка обзора не должна менять привязку версий уже запущенного задания.
        public Pending? Peek(DateTime nowUtc) => ReadPending(nowUtc, remember: false);

        private Pending? ReadPending(DateTime nowUtc, bool remember)
        {
            lock (_gate)
            {
                var model = Read();
                if (model == null) return null;

                var ids = model.AppIds
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                bool stale = nowUtc - model.StartedUtc > MaxAge || model.StartedUtc > nowUtc.AddDays(1);
                if (ids.Count == 0 || stale)
                {
                    Delete();
                    return null;
                }
                // Файл доступен на запись обычному процессу: версия проходит ту же проверку,
                // что и перед запуском winget. Файл прежнего клиента поля Versions не имеет.
                var versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (id, version) in model.Versions ?? new Dictionary<string, string>())
                    if (ids.Contains(id, StringComparer.OrdinalIgnoreCase) && CommandLineGuard.ValidateId(version))
                        versions[id] = version;

                var pending = new Pending(ids, model.InstallDrive, model.StartedUtc) { Versions = versions };
                if (remember) _loaded = pending;
                return pending;
            }
        }

        /// <summary>
        /// Версии для задания, которое продолжает прочитанную очередь: сравнивается сам список
        /// из <see cref="Load"/>, поэтому другое задание с теми же программами их не получит.
        /// </summary>
        public IReadOnlyDictionary<string, string> VersionsFor(IReadOnlyList<string> appIds)
        {
            lock (_gate)
                return _loaded != null && ReferenceEquals(_loaded.AppIds, appIds)
                    ? _loaded.Versions
                    : new Dictionary<string, string>();
        }

        private FileModel? Read()
        {
            try
            {
                if (!File.Exists(_path)) return null;
                var model = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(_path));
                if (model?.AppIds == null)
                {
                    Delete();
                    return null;
                }
                return model;
            }
            catch (JsonException ex)
            {
                AppLogger.Write($"[PendingInstallQueue] Очередь испорчена и сброшена: {ex.Message}");
                Delete();
                return null;
            }
            catch (Exception ex)
            {
                // Файл занят или недоступен — это не повод терять очередь: при
                // следующем запуске она прочитается.
                AppLogger.Write($"[PendingInstallQueue] Очередь сейчас не прочитана: {ex.Message}");
                return null;
            }
        }

        private void Write(FileModel model)
        {
            try
            {
                FileHelper.WriteAllTextAtomic(_path, JsonSerializer.Serialize(model));
            }
            catch (Exception ex)
            {
                // Очередь — удобство, а не условие установки: не записалась, значит
                // после перезагрузки просто не будет предложения продолжить.
                AppLogger.Write($"[PendingInstallQueue] Очередь не записана: {ex.Message}");
            }
        }

        private void Delete()
        {
            try { if (File.Exists(_path)) File.Delete(_path); }
            catch (Exception ex) { AppLogger.Write($"[PendingInstallQueue] Очередь не удалена: {ex.Message}"); }
        }

        private sealed class FileModel
        {
            public List<string> AppIds { get; set; } = new();
            public string? InstallDrive { get; set; }
            public DateTime StartedUtc { get; set; }
            public Dictionary<string, string>? Versions { get; set; }
        }
    }
}
