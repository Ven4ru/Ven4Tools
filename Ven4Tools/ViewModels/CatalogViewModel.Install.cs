using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Ven4Tools.Models;
using Ven4Tools.Services;

namespace Ven4Tools.ViewModels
{
    // Установка выбранных приложений (пачкой), общий прогресс, а также список
    // неуспешных установок с причиной и повтором. Часть CatalogViewModel.
    public sealed partial class CatalogViewModel
    {
        // ── Установка ────────────────────────────────────────────────────────────

        /// <summary>Сколько поставит кнопка: отмеченное, но недоступное в счёт не идёт.</summary>
        public int SelectedCount => Apps.Count(a => a.IsSelected && a.IsSelectable);

        /// <summary>
        /// Отметка строки изменилась. Кроме счётчика, заново опрашиваются команды
        /// («Установить выбранные», «Сохранить выбор»): WPF сам переспрашивает их только
        /// после ввода с мыши или клавиатуры, а отметка меняется и без него — пресетом,
        /// импортом списка, кодом набора, средствами автоматизации. Без явного вызова
        /// кнопки оставались неактивными до следующего движения мыши.
        /// </summary>
        private void OnRowSelectionChanged()
        {
            RefreshSelection();
            UpdateSpaceStatus();
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }

        private double _overallProgressPercentage;
        public double OverallProgressPercentage
        {
            get => _overallProgressPercentage;
            set => SetField(ref _overallProgressPercentage, value);
        }

        // Отдельно от StatusText (статус загрузки каталога) — раньше это были два
        // разных TextBlock (txtLoadingStatus сверху и txtOverallStatus в панели
        // установки справа), их нельзя было схлопывать в одно свойство.
        private string _installStatusText = "Готов";
        public string InstallStatusText { get => _installStatusText; set => SetField(ref _installStatusText, value); }

        /// <summary>Итог пачки установок — нужен тихому режиму для кода возврата и отчёта.</summary>
        internal sealed record InstallBatchResult(
            IReadOnlyList<AppRowViewModel> Installed,
            IReadOnlyList<(AppRowViewModel Row, string Message)> Failed,
            bool Cancelled,
            IReadOnlyList<AppRowViewModel> RebootRequired,
            IReadOnlyList<AppRowViewModel> AlreadyInstalled);

        /// <param name="unattended">
        /// Задание тихого режима. Когда оно задано с <see cref="UnattendedRequest.Silent"/>,
        /// ни один вопрос не показывается: ответы берутся из задания. null — обычная
        /// установка по кнопке.
        /// </param>
        /// <returns>null, если установка не началась (нечего ставить, занято, отказ на вопросе).</returns>
        private async Task<InstallBatchResult?> InstallSelectedAsync(UnattendedRequest? unattended = null)
        {
            bool silent = unattended?.Silent == true;
            // Порядок установки — тот, в котором программы выбрали или назвали в файле
            // ответа; компоненты — первыми, драйверные пакеты, которые почти всегда просят
            // перезагрузку, — в конце.
            var selected = InstallOrder.Arrange(
                Apps.Where(a => a.IsSelected && a.IsSelectable).ToList(),
                row => row.AppId, row => row.App.CategoryString,
                unattended?.AppIds ?? SelectedApps.Select(a => a.AppId).ToList());
            // Отмечено, пока доступность проверялась, а потом оказалось недоступно: раньше такие
            // программы молча выпадали, а итог говорил «ошибок: 0».
            var dropped = Apps.Where(a => a.IsSelected && a.IsInstallBlocked).ToList();
            if (selected.Count == 0)
            {
                if (!silent)
                    MessageBox.Show(dropped.Count > 0
                            ? $"Выбранные программы сейчас недоступны: {string.Join(", ", dropped.Select(d => d.DisplayName))}"
                            : "Выберите хотя бы одну программу!", "Ven4Tools", MessageBoxButton.OK, MessageBoxImage.Warning);
                return null;
            }
            if (silent)
            {
                if (InstallationService.IsBusy)
                {
                    Log("⚠️ Тихая установка не начата: уже идёт другая установка");
                    return null;
                }
            }
            else if (Views.UiGuards.WarnIfInstallBusy()) return null;

            if (unattended == null && PendingInstallQueue.Default.Peek(DateTime.UtcNow) != null &&
                MessageBox.Show("Новая установка заменит отложенную очередь. Продолжить?",
                    "Ven4Tools", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return null;

            using var session = InstallHistoryService.BeginSession();
            InstallProgress.Clear();
            ClearFailedInstalls();
            OverallProgressPercentage = 0;
            IsInstalling = true;

            // Шаг 1: точка восстановления. Отказ на вопросе — установка не начинается.
            // Сбой создания точки (WMI, служба восстановления) не должен оставить
            // IsInstalling поднятым: кнопка «Установить» осталась бы выключенной до перезапуска.
            bool prepared;
            try { prepared = await PrepareRestorePointAsync(unattended, silent, selected.Count); }
            catch
            {
                IsInstalling = false;
                throw;
            }
            if (!prepared)
            {
                IsInstalling = false;
                return null;
            }

            // Версии — те, что выбраны в момент нажатия: список версий может догрузиться и
            // сменить выбор строки уже посреди пачки.
            var versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in selected)
                if (row.PinnedVersion is { } pinned) versions[row.AppId] = pinned;

            // Состав пачки — в очередь на случай перезагрузки: если клиент не дойдёт до
            // конца, при следующем запуске он предложит поставить оставшееся.
            PendingInstallQueue.Default.Begin(selected.Select(r => r.AppId), SelectedInstallDrive.TrimEnd('\\'), versions);

            _installCts = new CancellationTokenSource();
            var token = _installCts.Token;
            InstallStatusText = $"⏳ Установка 0/{selected.Count + dropped.Count}...";

            // Шаг 2: приём хода установки от каждой программы.
            var progress = CreateBatchProgress();

            var pmConsentCache = new Dictionary<string, bool>();
            using var pmConsentLock = new SemaphoreSlim(1, 1);
            async Task<bool> ConfirmPmInstall(string pmName)
            {
                await pmConsentLock.WaitAsync();
                try
                {
                    if (pmConsentCache.TryGetValue(pmName, out bool cached)) return cached;
                    bool consented = silent
                        ? unattended!.AllowPackageManagers
                        : await Views.UiGuards.ConfirmPackageManagerInstallAsync(pmName);
                    pmConsentCache[pmName] = consented;
                    return consented;
                }
                finally { pmConsentLock.Release(); }
            }

            // Момент старта пачки — граница, по которой из общего журнала сбоев
            // отбираются записи именно этой установки, а не прошлых сеансов.
            var batchStartedUtc = DateTime.UtcNow;
            var tally = new InstallBatchTally();
            foreach (var row in dropped)
            {
                tally.FailedRows.Add((row, row.InstallBlockedReason));
                tally.Failed++;
                Log($"⏭ {row.DisplayName}: {row.InstallBlockedReason}");
            }
            bool cancelled = false;

            // Шаг 3: сами установки.
            // Одна задача на весь набор, программы — строго по очереди. Раньше на каждую
            // программу заводилась своя задача, и порядок определяло то, какая из них
            // первой дождётся общей блокировки установки: он менялся от запуска к запуску.
            // Блокировка по-прежнему берётся на каждую программу отдельно, чтобы между
            // программами набора могли пройти другие установки (повтор, Windows Update).
            // Набор (несколько программ или тихий режим) пропускает уже установленное
            // (InstallationService.InstallAppAsync, skipIfInstalled) и закрывает окна,
            // которые программы открывают сами после установки (NewAppWindowCloser).
            // Одиночная установка по кнопке ведёт себя как прежде.
            bool batchMode = silent || selected.Count > 1;
            var batch = Task.Run(async () =>
            {
              foreach (var row in selected)
              {
                await InstallBatchRowAsync(row, versions.GetValueOrDefault(row.AppId), selected.Count + dropped.Count, tally, progress, ConfirmPmInstall, batchMode, token);
              }

              // Упавшие из-за занятого Windows Installer (1618) — один повтор в конце набора:
              // к этому времени чужая или зависшая установка обычно уже закончилась.
              if (batchMode)
              {
                List<AppRowViewModel> busy;
                lock (tally.RowsLock)
                {
                    busy = tally.FailedRows.Where(f => InstallerLockGuard.IsMsiBusyFailure(f.Message)).Select(f => f.Row).ToList();
                    tally.FailedRows.RemoveAll(f => busy.Contains(f.Row));
                    tally.Failed -= busy.Count;
                }
                if (busy.Count > 0)
                {
                    Log($"🔁 Повтор в конце набора: {busy.Count} — не встали, пока Windows Installer был занят ({string.Join(", ", busy.Select(r => r.DisplayName))})");
                    foreach (var row in busy)
                        await InstallBatchRowAsync(row, versions.GetValueOrDefault(row.AppId), selected.Count + dropped.Count, tally, progress, ConfirmPmInstall, batchMode, token);
                }
              }
            }, token);

            try
            {
                await batch;
                // Шаг 4: итог.
                ReportBatchFinished(tally);

                await UpdateInstalledStatusAsync();
            }
            catch (OperationCanceledException)
            {
                InstallStatusText = "⏹️ Установка отменена";
                cancelled = true;
                // Часть набора уже встала: без пересчёта в списке «Установлено», а в карточке «Установить».
                try { await UpdateInstalledStatusAsync(); }
                catch (Exception ex) { AppLogger.Write(ex, "CatalogViewModel.CancelRefresh"); }
            }
            finally
            {
                IsInstalling = false;
                _installCts?.Dispose();
                _installCts = null;
                // Пачка дошла до конца — пусть и с ошибками или отменой: неудачи видны в
                // блоке «Не установлено» с повтором, а очередь нужна только на случай,
                // когда до этого места клиент не добрался.
                PendingInstallQueue.Default.Clear();
                // И после обычного завершения, и после отмены: то, что не встало,
                // пользователь должен увидеть здесь же, а не только в логе.
                PublishFailedInstalls(tally.FailedRows, batchStartedUtc);
                // Поставленное из набора убираем: кнопка считала его и обещала «Установить (4)» вместо одной.
                foreach (var row in tally.InstalledRows) row.IsSelected = false;
                LoadAvailableDisks();
                UpdateSpaceStatus();
            }

            return new InstallBatchResult(tally.InstalledRows, tally.FailedRows, cancelled, tally.RebootRows, tally.AlreadyInstalledRows);
        }

        /// <summary>Счётчики и списки одной пачки установок: заполняются по ходу, читаются в конце.</summary>
        private sealed class InstallBatchTally
        {
            public int Completed;
            public int Failed;
            public List<(AppRowViewModel Row, string Message)> FailedRows { get; } = new();
            public List<AppRowViewModel> InstalledRows { get; } = new();
            public List<AppRowViewModel> RebootRows { get; } = new();
            /// <summary>Уже стояли до набора и были пропущены (входят и в InstalledRows).</summary>
            public List<AppRowViewModel> AlreadyInstalledRows { get; } = new();
            /// <summary>Замок на списки: их дополняет задача установки.</summary>
            public object RowsLock { get; } = new();
        }

        /// <summary>
        /// Точка восстановления перед установкой: по ответу из задания либо по вопросу.
        /// </summary>
        /// <returns>false — на вопросе выбрана отмена, установку начинать нельзя.</returns>
        private async Task<bool> PrepareRestorePointAsync(UnattendedRequest? unattended, bool silent, int appCount)
        {
            // Точка восстановления: задание может ответить заранее. Без ответа тихий
            // режим её не создаёт (спросить некого), обычный — спрашивает, как всегда.
            if (unattended?.RestorePoint == true)
            {
                Log("🛡️ Создаю точку восстановления...");
                bool created = await SystemRestoreService.CreateRestorePointAsync("Ven4Tools — перед установкой");
                Log(created ? "✅ Точка восстановления создана" : "⚠️ Точка восстановления не создана (установка продолжается)");
            }
            else if (unattended?.RestorePoint == null && !silent && appCount >= 2)
            {
                var rpOutcome = await Views.UiGuards.ConfirmAndCreateRestorePointAsync(
                    $"Будет установлено приложений: {appCount}.\n\nСоздать точку восстановления Windows перед установкой?",
                    "Ven4Tools — перед установкой", Log);
                if (rpOutcome == Views.RestorePointOutcome.Cancelled)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Приёмник хода установки: обновляет строку программы в списке «Прогресс установки»
        /// и общую полоску. Создаётся в потоке интерфейса — туда же приходят и сообщения.
        /// </summary>
        private Progress<AppInstallProgress> CreateBatchProgress() =>
            new Progress<AppInstallProgress>(p =>
            {
                var existing = InstallProgress.FirstOrDefault(x => x.AppId == p.AppId);
                if (existing != null)
                {
                    existing.Status = p.Status;
                    existing.Percentage = p.Percentage;
                    // Phase/IsIndeterminate — те же поля, что двигают цвет и режим полоски
                    // в CatalogTab (InstallPhaseToBrushConverter, ProgressBar.IsIndeterminate).
                    // Без копирования сюда защитная ветка "existing != null" тихо теряла бы
                    // смену фазы, если бы когда-нибудь появился сценарий с пересозданием
                    // AppInstallProgress для того же AppId вместо мутации одного экземпляра.
                    existing.Phase = p.Phase;
                    existing.IsIndeterminate = p.IsIndeterminate;
                }
                else InstallProgress.Add(p);

                // EffectiveProgress, а не сырой Percentage — Percentage теперь считается
                // заново в каждой фазе (0-100% скачивание, отдельно 0-100% установка), и
                // усреднение по нему "прыгало" бы назад в момент переключения фаз.
                //
                // Шорткат "всё завершено" сверяется по Phase (Done/Error), а не по
                // Percentage>=100 — после разделения на фазы Percentage достигает 100
                // ещё в середине процесса (конец фазы «Загрузка», см. «🔐 Проверка
                // SHA256...» в InstallationService), когда сама установка (elevated-
                // процесс) ещё даже не запущена. Со старым условием общая полоска
                // «Диск установки» могла ложно показать 100%, пока это же приложение
                // по факту продолжало устанавливаться — ровно тот же класс бага,
                // который и была призвана исправить замена Percentage на
                // EffectiveProgress в Average() ниже, только для сиблингового условия.
                OverallProgressPercentage = InstallProgress.All(x => x.Phase is InstallPhase.Done or InstallPhase.Error)
                    ? 100
                    : InstallProgress.Average(x => x.EffectiveProgress);
            });

        /// <summary>Установка одной программы пачки под общей блокировкой установки.</summary>
        private async Task InstallBatchRowAsync(
            AppRowViewModel row, string? version, int total, InstallBatchTally tally, IProgress<AppInstallProgress> progress,
            Func<string, Task<bool>> confirmPmInstall, bool batchMode, CancellationToken token)
        {
            // Отмена во время ожидания и между программами — это отмена, а не
            // штатное завершение: иначе итог сообщал бы об успехе без неначатых программ.
            await InstallationService.InstallSemaphore.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                var startedUtc = DateTime.UtcNow;
                (bool Success, string Message, AppInstallProgress Progress) result;
                try
                {
                    result = await _installService!.InstallAppAsync(
                        row.App, _wingetSources, token, progress, SelectedInstallDrive, version, confirmPmInstall,
                        skipIfInstalled: batchMode);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Исключение одной программы обрывало весь набор: оставшиеся не ставились,
                    // а строка состояния застывала на «⏳ Установка». Считаем её неудачей и идём дальше.
                    AppLogger.Write(ex, "CatalogViewModel.InstallBatchRow");
                    tally.Failed++;
                    lock (tally.RowsLock) tally.FailedRows.Add((row, ex.Message));
                    InstallStatusText = $"⏳ Установка: {tally.Completed + tally.Failed}/{total} (✅ {tally.Completed} | ❌ {tally.Failed})";
                    return;
                }
                if (batchMode && result.Success && result.Message != InstallationService.AlreadyInstalledSkippedMessage)
                    NewAppWindowCloser.ScheduleClose(startedUtc, row.DisplayName, Log);
                if (result.Success)
                {
                    tally.Completed++;
                    lock (tally.RowsLock)
                    {
                        tally.InstalledRows.Add(row);
                        if (result.Message == InstallationService.AlreadyInstalledSkippedMessage)
                            tally.AlreadyInstalledRows.Add(row);
                        if (result.Progress.RebootRequired) tally.RebootRows.Add(row);
                    }
                    PendingInstallQueue.Default.MarkDone(row.AppId);
                    TrackVersion(row, version, result.Progress.Outcome, result.Message == InstallationService.AlreadyInstalledSkippedMessage);
                    row.JustInstalled = true;
                }
                else
                {
                    tally.Failed++;
                    lock (tally.RowsLock) tally.FailedRows.Add((row, result.Message));
                }
                InstallStatusText = $"⏳ Установка: {tally.Completed + tally.Failed}/{total} (✅ {tally.Completed} | ❌ {tally.Failed})";
            }
            finally { InstallationService.InstallSemaphore.Release(); }
        }

        /// <summary>
        /// Записывает выбранную версию как поставленную — только если установка подтверждена:
        /// «уже установлено» и «не удалось подтвердить» тоже успех, но версия там другая.
        /// </summary>
        private void TrackVersion(AppRowViewModel row, string? version, InstallOutcome outcome, bool skipped)
        {
            _ = InstallStatistics.ReportAsync(row.IsUserAdded, skipped, outcome, row.AppId);
            if (ShouldTrackVersion(version, outcome))
                _versionTracker.TrackInstall(row.AppId, version!, row.LatestVersion ?? version!);
        }

        internal static bool ShouldTrackVersion(string? version, InstallOutcome outcome) =>
            version != null && outcome == InstallOutcome.ConfirmedSuccess;

        /// <summary>Итог пачки: строка состояния, запись в журнал и уведомление.</summary>
        private void ReportBatchFinished(InstallBatchTally tally)
        {
            // При ошибках сразу указываем, где смотреть причину и как повторить —
            // иначе итог «ошибок: N» остаётся числом без объяснения.
            var parts = new List<string>();
            parts.Add(tally.Failed > 0
                ? tally.Completed > 0
                    ? $"⚠ Установка завершена. Успешно: {tally.Completed}, ошибок: {tally.Failed} — причины в блоке «Не установлено»"
                    : $"❌ Ничего не установлено. Ошибок: {tally.Failed} — причины в блоке «Не установлено»"
                : $"✅ Установка завершена. Успешно: {tally.Completed}, ошибок: {tally.Failed}");
            if (tally.AlreadyInstalledRows.Count > 0)
                parts.Add($". Уже были установлены, пропущено: {tally.AlreadyInstalledRows.Count}");
            // Одна просьба о перезагрузке на весь набор — в конце, а не посреди установки.
            if (tally.RebootRows.Count > 0)
                parts.Add($". Нужна перезагрузка: {string.Join(", ", tally.RebootRows.Select(r => r.DisplayName))}");
            // Части переводятся по одной: склеенную строку перевод не узнаёт.
            InstallStatusText = string.Concat(parts.Select(p => Tr(p)));
            Log(string.Concat(parts));

            // Чекбокс "Показывать уведомления о завершении установки" на «Настройках»
            // раньше сохранялся, но ничего не включал — уведомления не существовало.
            // Тост идёт через тот же механизм, что и уведомления об обновлениях
            // (трей-балун либо запись в лог как fallback без трея).
            if (tally.Completed > 0 && ProfileService.Current.NotifyInstallComplete)
            {
                UpdateBackgroundService.ShowNotification(
                    "Установка завершена",
                    tally.Failed > 0
                        ? $"Успешно установлено: {tally.Completed}, не удалось: {tally.Failed}."
                        : $"Успешно установлено: {tally.Completed}.");
            }
        }

        // ── Неуспешные установки: список причин и повтор ────────────────────────

        public bool HasFailedInstalls => FailedInstalls.Count > 0;

        public string FailedInstallsHeader => $"⚠️ Не установлено: {FailedInstalls.Count}";

        private void ClearFailedInstalls()
        {
            if (FailedInstalls.Count == 0) return;
            FailedInstalls.Clear();
            RaiseFailedInstallsChanged();
        }

        private void RaiseFailedInstallsChanged()
        {
            OnPropertyChanged(nameof(HasFailedInstalls));
            OnPropertyChanged(nameof(FailedInstallsHeader));
        }

        /// <summary>
        /// Собирает сводку неудач пачки: список строится по фактическим результатам
        /// установки (он полный), а способ и причина подтягиваются из журнала сбоев
        /// по AppId и времени. Если записи в журнале нет (например, строгий офлайн без
        /// кэша — там журнал не пишется), показываем сообщение самого установщика.
        /// </summary>
        private void PublishFailedInstalls(
            List<(AppRowViewModel Row, string Message)> failedRows, DateTime batchStartedUtc)
        {
            FailedInstalls.Clear();

            if (failedRows.Count > 0)
            {
                var journal = InstallFailureService.ReadAll();
                foreach (var (row, message) in failedRows)
                {
                    var record = InstallFailureReport.FindLatest(journal, row.AppId, batchStartedUtc);
                    string error = !string.IsNullOrWhiteSpace(record?.Error)
                        ? record!.Error
                        : (string.IsNullOrWhiteSpace(message) ? "Причина неизвестна" : message);

                    FailedInstalls.Add(new FailedInstallViewModel(
                        row.DisplayName,
                        InstallFailureReport.MethodLabel(record?.Method),
                        error,
                        item => RetryFailedInstallAsync(row, item)));
                }
            }

            RaiseFailedInstallsChanged();
        }

        /// <summary>
        /// Повтор одной неудачной установки — тем же путём, что и обычная установка
        /// из каталога (<c>InstallationService.InstallAppAsync</c>), под тем же общим
        /// семафором. Никакой отдельной ветки установки здесь нет.
        /// </summary>
        private async Task RetryFailedInstallAsync(AppRowViewModel row, FailedInstallViewModel item)
        {
            if (Views.UiGuards.WarnIfInstallBusy()) return;

            _installService ??= new InstallationService();
            item.RetryStatus = "⏳ Повторная установка...";
            Log($"🔁 Повтор установки: {row.DisplayName}");

            // То же правило, что у списка и карточки, по свежей проверке.
            _availabilityChecker.ClearCache();
            using (var sem = new SemaphoreSlim(1))
                await CheckOneAvailabilityAsync(row, sem);
            if (row.IsInstallBlocked)
            {
                item.UpdateFailure(item.Method, row.InstallBlockedReason);
                item.RetryStatus = "❌ Повтор не удался";
                Log($"⏭ {row.DisplayName}: {row.InstallBlockedReason}");
                return;
            }
            if (Views.UiGuards.WarnIfInstallBusy())
            {
                item.RetryStatus = "";
                return;
            }

            var retryStartedUtc = DateTime.UtcNow;
            var progress = new Progress<AppInstallProgress>(p => item.RetryStatus = p.Status);

            // Между программами идущей пачки повтор встаёт в ту же очередь, а кнопка «Отмена»
            // принадлежит пачке; без пачки она отменяет повтор.
            bool ownsCancel = !IsInstalling;
            using var cts = new CancellationTokenSource();
            if (ownsCancel)
            {
                _installCts = cts;
                IsInstalling = true;
            }
            (bool Success, string Message, AppInstallProgress Progress) result;
            string? version = row.PinnedVersion;
            try
            {
                await InstallationService.InstallSemaphore.WaitAsync(cts.Token);
                try
                {
                    result = await _installService.InstallAppAsync(
                        row.App, _wingetSources, cts.Token, progress, SelectedInstallDrive,
                        version, Views.UiGuards.ConfirmPackageManagerInstallAsync);
                }
                finally
                {
                    InstallationService.InstallSemaphore.Release();
                }
            }
            catch (OperationCanceledException)
            {
                if (cts.IsCancellationRequested)
                {
                    item.RetryStatus = "⏹️ Установка отменена";
                    Log($"⏹️ Установка {row.DisplayName} прервана");
                    return;
                }
                // Отмены пользователем не было — долетевшее исключение это внутренний
                // таймаут (например HttpClient.Timeout на прямой загрузке). Раньше
                // этот путь не ловился: строка на весь оставшийся сеанс замирала на
                // "⏳ Повторная установка...", а исключение тихо гасилось центральным
                // RelayCommand.FromAsync без всякого следа для пользователя.
                item.RetryStatus = "❌ Повтор не удался (таймаут)";
                Log($"❌ Повторная установка не удалась (таймаут): {row.DisplayName}");
                return;
            }
            finally
            {
                if (ownsCancel)
                {
                    _installCts = null;
                    IsInstalling = false;
                }
            }

            InstallNotice.Show(row.DisplayName, result.Success, result.Message);
            if (result.Success)
            {
                row.JustInstalled = true;
                row.IsSelected = false;
                // Та же запись версии, что и в обычной пакетной установке
                // (InstallSelectedAsync выше в этом файле).
                TrackVersion(row, version, result.Progress.Outcome, result.Message == InstallationService.AlreadyInstalledSkippedMessage);
                Log($"✅ Повторная установка удалась: {row.DisplayName}");
                FailedInstalls.Remove(item);
                RaiseFailedInstallsChanged();
                // Иначе строка состояния и дальше звала в блок «Не установлено», которого уже нет.
                string status = Tr($"✅ {row.DisplayName}: повтор удался");
                if (FailedInstalls.Count > 0)
                    status += ". " + Tr($"Не установлено: {FailedInstalls.Count}");
                if (result.Progress.RebootRequired)
                    status += Tr($". Нужна перезагрузка: {row.DisplayName}");
                InstallStatusText = status;
                await UpdateInstalledStatusAsync();
                LoadAvailableDisks();
                UpdateSpaceStatus();
                return;
            }

            // Не встало снова — показываем свежую причину вместо причины первой попытки.
            var record = InstallFailureReport.FindLatest(
                InstallFailureService.ReadAll(), row.AppId, retryStartedUtc);
            item.UpdateFailure(
                InstallFailureReport.MethodLabel(record?.Method),
                !string.IsNullOrWhiteSpace(record?.Error)
                    ? record!.Error
                    : (string.IsNullOrWhiteSpace(result.Message) ? "Причина неизвестна" : result.Message));
            item.RetryStatus = "❌ Повтор не удался";
            Log($"❌ Повторная установка не удалась: {row.DisplayName}");
        }
    }
}
