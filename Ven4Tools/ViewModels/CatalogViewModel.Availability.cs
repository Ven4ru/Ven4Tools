using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Ven4Tools.Services;

namespace Ven4Tools.ViewModels
{
    // Проверка доступности приложений, загрузка списка версий, статус установленности
    // (включая кнопку запуска), альтернативные источники и карточка приложения.
    // Часть CatalogViewModel.
    public sealed partial class CatalogViewModel
    {
        // ── Доступность / установленность / Play ───────────────────────────────

        private bool _isCheckingAvailability;

        // Соответствует RefreshAvailability_Click оригинала: только проверка
        // доступности, лог "Проверка завершена" и снятие флага сразу после —
        // btnRefreshAvailability должна разблокироваться сразу, без ожидания
        // версий/статуса установки. Не объединять с InitialLoadAvailabilityAsync
        // ниже — иначе кнопка остаётся disabled дольше, чем показывает лог
        // (ровно это ловит AuditFixesCatalogFlowTests.Полный_Проход_Каталог).
        private async Task RefreshAvailabilityAsync()
        {
            // Две проверки сразу затоптали бы друг другу _isCheckingAvailability. Но и молча
            // выйти нельзя: «Обновить каталог» во время проверки пересоздаёт строки, и новые
            // навсегда оставались в «⏳ Проверка доступности...». Запоминаем и повторяем.
            if (_isCheckingAvailability) { _availabilityRerun = true; return; }
            do
            {
                _availabilityRerun = false;
                await RefreshAvailabilityOnceAsync();
            }
            while (_availabilityRerun);
        }

        private bool _availabilityRerun;

        private async Task RefreshAvailabilityOnceAsync()
        {
            _isCheckingAvailability = true;
            // CommandManager.RequerySuggested (см. RelayCommand) перепроверяет CanExecute
            // только на стандартные UI-события (фокус, клавиатура/мышь) — простая смена
            // приватного поля этого не вызывает. Без явного RaiseCanExecuteChanged кнопка
            // могла оставаться закэшированно disabled уже после того, как флаг снят
            // (см. AuditFixesCatalogFlowTests.Полный_Проход_Каталог — ElementNotEnabledException).
            RefreshAvailabilityCommand.RaiseCanExecuteChanged();
            try
            {
                // Без сброса кэша повторное нажатие кнопки в течение TTL (5 минут,
                // см. AvailabilityChecker.cacheDuration) просто повторяло старые
                // результаты — оригинальный RefreshAvailability_Click всегда чистил кэш.
                _availabilityChecker.ClearCache();
                Log("🔄 Запущена свежая проверка доступности...");

                using var sem = new SemaphoreSlim(5);
                var tasks = Apps.Select(row => CheckOneAvailabilityAsync(row, sem)).ToList();
                await Task.WhenAll(tasks);

                Log($"✅ Проверка завершена: {Apps.Count(a => a.Availability == AppRowViewModel.RowAvailability.Available)} доступно, " +
                    $"{Apps.Count(a => a.Availability == AppRowViewModel.RowAvailability.Unavailable)} недоступно, " +
                    $"{Apps.Count(a => a.Availability == AppRowViewModel.RowAvailability.RegionBlocked)} заблокировано в регионе");
            }
            finally
            {
                _isCheckingAvailability = false;
                RefreshAvailabilityCommand.RaiseCanExecuteChanged();
            }
        }

        // Путь первичной загрузки каталога (и смены порядка источников) — после
        // самой проверки доступности ЕЩЁ продолжает версиями/статусом установки,
        // как оригинальный LoadApps()/OnSourceOrderChanged, но это НЕ должно
        // держать btnRefreshAvailability заблокированной все эти секунды.
        private async Task InitialLoadAvailabilityAsync()
        {
            await RefreshAvailabilityAsync();
            await FetchVersionsPhase2Async();
            await UpdateInstalledStatusAsync();
        }

        private async Task CheckOneAvailabilityAsync(AppRowViewModel row, SemaphoreSlim sem)
        {
            // Сбрасываем счётчик ретраев перед первой проверкой — иначе остаток от
            // предыдущего прогона (RefreshAvailability) показал бы «Повторная
            // проверка...» уже на первой обычной проверке.
            row.RetryAttempt = 0;
            var availability = await CheckAvailabilityOnceAsync(row, sem);

            // Соответствует оригинальному CheckSingleAppAvailability: добавленные
            // пользователем приложения (произвольный winget/choco ID) — единственные,
            // для которых имеет смысл повторить проверку при первом Unavailable,
            // прежде чем показать красный статус. Каталожные приложения не ретраятся —
            // так же вело себя CheckAppAvailabilityFromCatalog в оригинале.
            // RegionBlocked намеренно не ретраится: геоблок не транзиентная сетевая ошибка,
            // в отличие от того, ради чего существует ретрай; строка разблокируется сама
            // при следующей полной проверке, если замер изменится (например, включится VPN).
            int attempt = 1;
            while (availability == AppRowViewModel.RowAvailability.Unavailable && row.IsUserAdded && attempt < 3)
            {
                // Номер попытки для тултипа «⏳ Повторная проверка... (attempt/3)» —
                // выставляем до перехода в Checking, чтобы StatusTooltip уже знал счётчик.
                row.RetryAttempt = attempt;
                row.Availability = AppRowViewModel.RowAvailability.Checking;
                try { await Task.Delay(2000, _availabilityCts.Token); }
                catch (OperationCanceledException) { break; }
                attempt++;
                availability = await CheckAvailabilityOnceAsync(row, sem);
            }

            row.RetryAttempt = 0;
            row.Availability = availability;
            // Счётчик кнопки и место на диске считают только то, что можно поставить.
            if (row.IsSelected) OnRowSelectionChanged();
        }

        private async Task<AppRowViewModel.RowAvailability> CheckAvailabilityOnceAsync(AppRowViewModel row, SemaphoreSlim sem)
        {
            await sem.WaitAsync();
            try
            {
                var (status, sizeMB) = await _availabilityChecker.CheckAppAvailabilityWithSize(row.App);
                if (status == AvailabilityChecker.AvailabilityStatus.Available)
                    row.AvailableSizeMB = sizeMB;
                return status switch
                {
                    AvailabilityChecker.AvailabilityStatus.Available     => AppRowViewModel.RowAvailability.Available,
                    AvailabilityChecker.AvailabilityStatus.Unavailable   => AppRowViewModel.RowAvailability.Unavailable,
                    AvailabilityChecker.AvailabilityStatus.RegionBlocked => AppRowViewModel.RowAvailability.RegionBlocked,
                    _                                                    => AppRowViewModel.RowAvailability.Unknown
                };
            }
            catch { return AppRowViewModel.RowAvailability.Unknown; }
            finally { sem.Release(); }
        }

        private async Task<bool> FetchVersionsForRowAsync(AppRowViewModel row)
        {
            // В этих режимах проверка доступности в сеть не ходит — список версий тоже не должен.
            if (OfflineService.IsOffline || ProfileService.Current.ParanoidMode) return false;
            if (string.IsNullOrEmpty(row.App.AlternativeId)) return false;
            var versions = await WingetVersionsService.FetchVersionsAsync(row.App.AlternativeId);
            if (versions.Count == 0) return false;
            Application.Current?.Dispatcher.Invoke(() =>
            {
                string? pinned = row.PinnedVersion;
                if (!row.SetVersions(versions))
                    Log($"⚠ {row.DisplayName}: версии {pinned} в winget больше нет, выбрана последняя");
            });
            return true;
        }

        private async Task FetchVersionsPhase2Async()
        {
            using var sem = new SemaphoreSlim(3);
            var tasks = Apps
                .Where(r => !string.IsNullOrEmpty(r.App.AlternativeId) && r.Availability != AppRowViewModel.RowAvailability.Unavailable)
                .Select(row => Task.Run(async () =>
                {
                    await sem.WaitAsync();
                    try { return await FetchVersionsForRowAsync(row); }
                    finally { sem.Release(); }
                }));
            var results = await Task.WhenAll(tasks);
            // Соответствует AddLog($"✅ Версии загружены для {loaded} приложений") из
            // code-behind вкладки, удалённого при переносе на MVVM, — строка
            // потерялась при рефакторинге, её ждёт AuditFixesUiTests (первичная загрузка
            // каталога считается завершённой только по этой строке).
            Log($"✅ Версии загружены для {results.Count(ok => ok)} приложений");
        }

        private int _installedChangesSeen;

        /// <summary>Пересчитать статус строк, если с прошлого раза что-то ставили или удаляли.</summary>
        public void RefreshInstalledIfChanged()
        {
            if (_installedChangesSeen == InstalledAppsChanges.Version || !IsInitialLoadDone || IsInstalling) return;
            _ = UpdateInstalledStatusAsync().ContinueWith(
                t => AppLogger.Write(t.Exception!, "Ошибка обновления статуса установленных"),
                TaskContinuationOptions.OnlyOnFaulted);
        }

        private async Task UpdateInstalledStatusAsync()
        {
            _installedChangesSeen = InstalledAppsChanges.Version;
            await _installedAppsService.RefreshAsync();
            AppLaunchResolver.InvalidateCache();
            // Первый TryResolve после InvalidateCache перестраивает весь индекс (реестр +
            // .lnk Start Menu + COM на каждый ярлык) — синхронно это фризило бы UI-поток,
            // поэтому строим индекс на фоне один раз, а сам цикл ниже — уже дешёвый lookup.
            //
            // Индекс нужен ТОЛЬКО для Play-кнопки (row.LaunchPath). Базовый статус
            // «установлено»/«есть обновление» от него не зависит, поэтому сбой построения
            // индекса не должен обрывать весь метод до цикла — иначе ни одна строка не
            // получит IsInstalled/InstalledVersion/HasUpdate. Ловим здесь и продолжаем:
            // при падении row.LaunchPath останется null у всех строк, кнопка «▶ Запустить»
            // в этот раз просто не покажется (ShowPlayButton/CanLaunch завязаны на LaunchPath).
            // indexReady=false запрещает цикл ниже вызывать TryResolve вообще: при
            // сбое построения фонового индекса _index остаётся null, а TryResolve сам
            // строит его внутри GetOrBuildIndex — уже СИНХРОННО и на потоке вызывающего.
            // Раньше при сбое EnsureIndexBuiltAsync цикл ниже всё равно звал TryResolve
            // на первой попавшейся строке, воспроизводя тот самый фриз UI (полное
            // перечисление реестра + .lnk Start Menu + COM на каждый ярлык), который
            // EnsureIndexBuiltAsync существует, чтобы предотвратить — вопреки
            // собственному логу ниже, обещающему, что кнопка просто будет недоступна.
            bool indexReady = true;
            try
            {
                await AppLaunchResolver.EnsureIndexBuiltAsync();
            }
            catch (Exception ex)
            {
                indexReady = false;
                Log($"⚠️ Не удалось построить индекс для кнопки запуска — сама проверка установленных приложений продолжится, но кнопка «▶ Запустить» в этот раз недоступна: {ex.Message}");
            }

            int installed = 0, outdated = 0, launchable = 0;
            foreach (var row in Apps)
            {
                string wingetId = !string.IsNullOrEmpty(row.App.AlternativeId) ? row.App.AlternativeId! : row.AppId;
                bool isInstalled = _installedAppsService.IsInstalled(wingetId);
                row.IsInstalled = isInstalled;
                // «Только что установлено» держится, пока программу видит winget; у записей без
                // пакета winget проверить нечем, там отметка живёт до удаления из карточки.
                if (!isInstalled && row.JustInstalled && !string.IsNullOrEmpty(row.App.AlternativeId) && !IsInstalling)
                    row.JustInstalled = false;

                if (isInstalled)
                {
                    string version = _installedAppsService.GetInstalledVersion(wingetId);
                    row.InstalledVersion = version;
                    ApplyUpdateMark(row);
                    row.LaunchPath = indexReady ? AppLaunchResolver.TryResolve(row.DisplayName) : null;
                    // Кнопки запуска нет — выясняем, отклонён ли exe проверкой прав на
                    // каталог. Раньше причина уходила только в app.log, и отсутствие
                    // кнопки у Steam/Battle.net/PowerToys выглядело как поломка клиента.
                    row.LaunchBlockedReason = (indexReady && row.LaunchPath == null)
                        ? AppLaunchResolver.TryExplainMissing(row.DisplayName)
                        : null;
                    installed++;
                    if (row.HasUpdate) outdated++;
                    if (row.LaunchPath != null) launchable++;
                }
                else
                {
                    row.InstalledVersion = null;
                    row.HasUpdate = false;
                    row.IsUpdateIgnored = false;
                    row.LaunchPath = null;
                    row.LaunchBlockedReason = null;
                }
            }

            if (installed > 0) Log($"📦 Уже установлено: {installed} из {Apps.Count} приложений (кнопка запуска — у {launchable})");
            if (outdated > 0) Log($"🆙 Доступно обновлений: {outdated}");
            if (ProfileService.Current.HideInstalled) AppsView.Refresh();

            // Ответ winget придёт позже и обновит отметки через AvailableUpdates.Changed.
            if (!ProfileService.Current.ParanoidMode && !OfflineService.IsOffline)
                _ = AvailableUpdates.RefreshIfStaleAsync().ContinueWith(
                    t => AppLogger.Write(t.Exception!, "Ошибка проверки обновлений программ"),
                    TaskContinuationOptions.OnlyOnFaulted);
        }

        /// <summary>
        /// «🆙 новая версия» — по тому же списку, что «Обзор» и «Установленные». Пока winget не
        /// ответил, по версиям из каталога winget, как раньше.
        /// </summary>
        private void ApplyUpdateMark(AppRowViewModel row)
        {
            string wingetId = !string.IsNullOrEmpty(row.App.AlternativeId) ? row.App.AlternativeId! : row.AppId;
            if (AvailableUpdates.IsKnown)
                row.UpdateVersion = AvailableUpdates.Find(wingetId)?.Available;
            else
                row.UpdateVersion = !string.IsNullOrEmpty(row.InstalledVersion) && row.InstalledVersion != row.LatestVersion
                    ? row.LatestVersion : null;
            row.HasUpdate = row.IsInstalled && row.UpdateVersion != null;
            // Пропуск действует только для той версии, которую пользователь явно отложил.
            // Вышла более новая — совпадения нет, метка возвращается сама.
            row.IsUpdateIgnored = row.HasUpdate
                && _ignoredUpdatesService.GetIgnoredVersion(row.AppId) == row.UpdateVersion;
        }

        private void OnAvailableUpdatesChanged() =>
            Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
            {
                foreach (var row in Apps) ApplyUpdateMark(row);
            }));

        private async Task SuggestAlternativeAsync(AppRowViewModel row)
        {
            Log($"🔍 Поиск альтернативы для: {row.DisplayName}");
            var owner = OwnerWindowProvider?.Invoke();
            var dialog = new AlternativeSourceDialog(row.DisplayName, HashHelper.HasExpectedHash(row.App.Sha256)) { Owner = owner };
            if (dialog.ShowDialog() != true) return;

            // Два независимых условия, а не if/else-if: окно позволяет указать и пакет
            // winget, и ссылку одновременно. При else-if заполненная ссылка молча терялась,
            // если пользователь ещё и выбрал пакет из списка.
            if (dialog.SelectedPackage != null)
            {
                bool packageChanged = row.App.AlternativeId != dialog.SelectedPackage.Id;
                _appManager.SaveAlternativeSource(row.AppId, dialog.SelectedPackage.Id, null);
                Log($"✅ Сохранён Winget ID: {dialog.SelectedPackage.Id} для {row.DisplayName}");
                if (packageChanged)
                {
                    row.ResetVersions();
                    _ = FetchVersionsForRowAsync(row).ContinueWith(
                        t => AppLogger.Write(t.Exception!, "Ошибка загрузки версий приложения"),
                        TaskContinuationOptions.OnlyOnFaulted);
                }
            }
            if (!string.IsNullOrEmpty(dialog.CustomUrl))
            {
                _appManager.SaveAlternativeSource(row.AppId, null, dialog.CustomUrl);
                Log($"✅ Сохранена ссылка: {dialog.CustomUrl} для {row.DisplayName}");
            }
            await Task.Delay(500);
            using var sem = new SemaphoreSlim(1);
            await CheckOneAvailabilityAsync(row, sem);
        }

        private void OpenCard(AppRowViewModel row)
        {
            var owner = OwnerWindowProvider?.Invoke();

            var cardVm = new AppCardViewModel(row, Views.UiGuards.ConfirmPackageManagerInstallAsync, SelectedInstallDrive);
            var window = new Views.AppCardWindow(cardVm) { Owner = owner };
            window.ShowDialog();
            if (cardVm.Changed) RefreshInstalledIfChanged();
        }
    }
}
