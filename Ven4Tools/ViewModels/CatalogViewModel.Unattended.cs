using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ven4Tools.Services;

namespace Ven4Tools.ViewModels
{
    // Установка набора по заданию — из командной строки или файла ответа
    // (см. Services/UnattendedRequest.cs). Часть CatalogViewModel. Идёт тем же путём,
    // что и кнопка «Установить»: отмечает строки каталога и запускает обычную пачку,
    // поэтому проверки источников, хеши и журнал сбоев работают без отдельной копии.
    public sealed partial class CatalogViewModel
    {
        private Task? _initialLoad;

        /// <summary>
        /// Первая загрузка каталога — одна на сеанс, кто бы её ни запросил первым:
        /// вкладка при открытии или тихий режим, которому нужно дождаться её конца.
        /// </summary>
        /// <summary>Первая загрузка каталога завершилась (успешно или нет).</summary>
        public bool IsInitialLoadDone => _initialLoad?.IsCompleted == true;

        public Task EnsureLoadedAsync() => _initialLoad ??= LoadAsync();

        public async Task<UnattendedReport> RunUnattendedAsync(UnattendedRequest request)
        {
            var report = new UnattendedReport { StartedUtc = DateTime.UtcNow.ToString("o") };
            UnattendedReport Finish(int exitCode, string message)
            {
                report.ExitCode = exitCode;
                report.Message = message;
                report.FinishedUtc = DateTime.UtcNow.ToString("o");
                Log($"🤖 Установка по заданию: {message}");
                // С окном итог виден и без журнала: продолжение набора могло не начаться вовсе.
                if (!request.Silent && exitCode != UnattendedExitCode.Success && exitCode != UnattendedExitCode.PartialFailure)
                    InstallStatusText = $"⚠ Установка не началась: {message}";
                return report;
            }

            Log($"🤖 Установка по заданию: приложений в задании — {request.AppIds.Count}" +
                (request.Silent ? ", тихий режим" : ""));

            await EnsureLoadedAsync();
            if (Apps.Count == 0)
                return Finish(UnattendedExitCode.NothingToInstall, "каталог не загрузился — устанавливать нечего");

            if (request.InstallDrive != null)
            {
                var disk = AvailableDisks.FirstOrDefault(
                    d => string.Equals(d.Name, request.InstallDrive, StringComparison.OrdinalIgnoreCase));
                if (disk == null)
                    return Finish(UnattendedExitCode.InvalidRequest, $"диск {request.InstallDrive} недоступен");
                SelectedDisk = disk;
            }

            // Отметки, оставшиеся от прошлых действий, в задание не входят.
            foreach (var row in Apps.Where(a => a.IsSelected).ToList()) row.IsSelected = false;

            var rows = new List<AppRowViewModel>();
            foreach (string id in request.AppIds)
            {
                var row = Apps.FirstOrDefault(a => string.Equals(a.AppId, id, StringComparison.OrdinalIgnoreCase));
                if (row == null) report.NotFound.Add(id);
                else rows.Add(row);
            }

            // Проверка каталога после загрузки идёт в фоне: без ожидания все строки ещё
            // «проверяются», и заведомо недоступное шло по всем источникам подряд.
            await CheckRequestedAvailabilityAsync(rows);

            var versions = PendingInstallQueue.Default.VersionsFor(request.AppIds);
            foreach (var row in rows)
            {
                if (!row.IsSelectable) report.Unavailable.Add(row.AppId);
                else if (versions.TryGetValue(row.AppId, out string? version)) row.RestoreVersion(version);
                // Недоступное отмечается тоже: пачка его не ставит, но называет в «Не установлено».
                if (!row.JustInstalled) row.IsSelected = true;
            }

            if (!Apps.Any(a => a.IsSelected && a.IsSelectable))
                return Finish(UnattendedExitCode.NothingToInstall,
                    "ни одно приложение из задания не найдено в каталоге или недоступно для установки");

            var result = await InstallSelectedAsync(request);
            if (result == null)
                return Finish(UnattendedExitCode.NothingToInstall, "идёт другая установка или на вопрос ответили отказом");

            // Пропущенные как уже установленные идут отдельным списком: «Installed» —
            // то, что поставлено в этом запуске.
            report.Installed.AddRange(result.Installed.Except(result.AlreadyInstalled).Select(r => r.AppId));
            report.AlreadyInstalled.AddRange(result.AlreadyInstalled.Select(r => r.AppId));
            report.Failed.AddRange(result.Failed
                .Where(f => !report.Unavailable.Contains(f.Row.AppId))
                .Select(f => new UnattendedFailure { Id = f.Row.AppId, Reason = f.Message }));
            report.RebootRequired.AddRange(result.RebootRequired.Select(r => r.AppId));

            // Отменённая пачка может оставить часть приложений не начатыми: в отчёте
            // они должны быть видны, а не пропасть между «установлено» и «ошибка».
            if (result.Cancelled)
            {
                foreach (var row in Apps.Where(a => a.IsSelected && !a.JustInstalled))
                    if (report.Failed.All(f => f.Id != row.AppId) && !report.Unavailable.Contains(row.AppId))
                        report.Failed.Add(new UnattendedFailure { Id = row.AppId, Reason = "установка отменена" });
            }

            bool allGood = report.Failed.Count == 0 && report.NotFound.Count == 0 && report.Unavailable.Count == 0;
            return Finish(
                allGood ? UnattendedExitCode.Success : UnattendedExitCode.PartialFailure,
                $"установлено {report.Installed.Count}, уже было {report.AlreadyInstalled.Count}, не удалось {report.Failed.Count}, " +
                $"нет в каталоге {report.NotFound.Count}, недоступно {report.Unavailable.Count}");
        }

        private static readonly TimeSpan UnavailableRecheckDelay = TimeSpan.FromSeconds(5);

        /// <summary>Доступность программ задания. Отказ перепроверяется один раз: после перезагрузки сеть поднимается не сразу.</summary>
        private async Task CheckRequestedAvailabilityAsync(IReadOnlyList<AppRowViewModel> rows)
        {
            using var sem = new SemaphoreSlim(5);
            await Task.WhenAll(rows.Select(row => CheckOneAvailabilityAsync(row, sem)));

            var blocked = rows.Where(row => row.IsInstallBlocked).ToList();
            if (blocked.Count == 0) return;
            await Task.Delay(UnavailableRecheckDelay);
            _availabilityChecker.ClearCache();
            await Task.WhenAll(blocked.Select(row => CheckOneAvailabilityAsync(row, sem)));
        }
    }
}
