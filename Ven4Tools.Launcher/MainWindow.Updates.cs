using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Ven4Tools.Launcher.Services;

namespace Ven4Tools.Launcher
{
    public partial class MainWindow
    {
        private string ContinuationFile => Path.Combine(_dataFolderPath, "update-all.json");
        private UpdateContinuation? _continuation;

        private async Task ContinueClientUpdateAsync()
        {
            var plan = _continuation;
            _continuation = null;
            if (plan == null) return;
            var target = _availableVersions.FirstOrDefault(v => v.IsLatest);
            var installed = ReadInstalledClientVersion();
            if (target == null || installed == null ||
                !plan.Matches(LauncherInstallation.GetCurrentVersion(), target.Version, target.ExpectedSha256, DateTime.UtcNow))
            {
                AddLog(Tr("План обновления изменился. Проверьте версии ещё раз."));
                return;
            }
            if (!VersionComparer.IsNewer(target.Version, installed)) return;
            using var lease = TryBeginOperation("Обновление клиента", TimeSpan.FromMinutes(30));
            if (lease != null) await DownloadVersionAsync(target, lease.Token);
        }

        private async void UpdateAll_Click(object sender, RoutedEventArgs e)
        {
            if (_isUiTestMode) return;
            using var lease = TryBeginOperation("Обновить всё", Timeout.InfiniteTimeSpan);
            if (lease == null) return;
            await InstallUpdateCoreAsync(true);
        }

        private async Task CheckForUpdatesAsync()
        {
            try
            {
                AddLog("🔍 Проверка обновлений лаунчера...");
                btnCheckUpdates.IsEnabled = false;

                // Кнопка обновляет не только статус лаунчера, но и список
                // клиентских версий (CDN + GitHub-релизы).
                await LoadVersionsAsync();

                btnUpdateAll.Visibility = Visibility.Collapsed;
                var updateSvc = new LauncherUpdateService(AddLog, _downloadSource);
                var updateInfo = await updateSvc.CheckForUpdateAsync();

                if (updateInfo != null && updateInfo.HasUpdate)
                {
                    AddLog($"📢 Найдено обновление лаунчера: {updateInfo.LatestVersion}");
                    AddLog($"📝 {ReleaseNotesText.ForLanguage(updateInfo.ReleaseNotes, LauncherLanguage.Current)}");
                    btnInstallUpdate.Visibility = Visibility.Visible;
                    if (_clientUpdateAvailable && _availableVersions.Any(v => v.IsLatest && DownloadValidator.IsValidSha256(v.ExpectedSha256)))
                        btnUpdateAll.Visibility = Visibility.Visible;
                }
                else
                {
                    AddLog("✅ У вас последняя версия лаунчера");
                    btnInstallUpdate.Visibility = Visibility.Collapsed;
                }
            }
            catch (Exception ex)
            {
                AddLog($"❌ Ошибка проверки обновлений: {ex.Message}");
            }
            finally
            {
                btnCheckUpdates.IsEnabled = true;
            }
        }

        private void BtnCheckUpdates_Click(object sender, RoutedEventArgs e)
        {
            if (_isUiTestMode)
            {
                AddLog("UI test: проверка обновлений");
                return;
            }

            _ = CheckForUpdatesAsync();
        }

        private async void BtnInstallUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (_isUiTestMode)
            {
                AddLog("UI test: установка обновления лаунчера");
                return;
            }

            // Успешное обновление завершает лаунчер, поэтому посреди загрузки или
            // установки клиента оно обрывало бы их на полпути (вплоть до прерванного
            // переноса папки клиента). Из «Установить компоненты» InstallUpdateCoreAsync
            // вызывается напрямую — там слот уже занят этой же сессией.
            using var lease = TryBeginOperation("Обновление лаунчера", Timeout.InfiniteTimeSpan);
            if (lease == null) return;

            await InstallUpdateCoreAsync();
        }

        /// <summary>
        /// Итог самообновления с прошлого запуска (его пишет установщик). Об успехе —
        /// строка в журнале; о неудаче — ещё и окно, если лаунчер открыт не в трее:
        /// без него человек нажимал «Обновить» снова и снова, не зная, что мешает.
        /// </summary>
        private void ReportLauncherUpdateResult()
        {
            var plan = UpdateContinuation.Consume(ContinuationFile);
            var result = LauncherUpdateResult.ReadAndClear();
            if (result is not { } r) return;

            if (r.Succeeded)
            {
                if (plan?.Launcher == r.Version) _continuation = plan;
                AddLog($"✅ Лаунчер обновлён до версии {r.Version}");
                return;
            }

            string reason = r.DescribeFailure();
            AddLog($"⚠️ Обновление лаунчера до {r.Version} не установлено: {reason}. Оставлена прежняя версия.");
            if (_startMinimized) return;

            MessageBox.Show(
                $"Обновление лаунчера до версии {r.Version} не установилось: {reason}.\n\n" +
                "Оставлена прежняя версия, она работает как обычно. Попробуйте обновиться ещё раз " +
                "кнопкой «Обновить лаунчер» или скачайте установщик с ven4tools.ru.",
                "Обновление лаунчера", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private async Task InstallUpdateCoreAsync(bool both = false)
        {
            bool handoff = false;
            try
            {
                AddLog("📥 Начинаем скачивание обновления лаунчера...");
                // Запрет сна снимается и при успехе: установщик обновления ждёт выхода
                // лаунчера, и держать компьютер бодрствующим дальше незачем.
                using var keepAwake = SleepBlocker.Acquire("обновление лаунчера");
                btnInstallUpdate.Visibility = Visibility.Collapsed;

                var updateSvc = new LauncherUpdateService(AddLog, _downloadSource);

                // CheckForUpdateAsync уже возвращает готовый UpdateInfo с SHA256 и
                // ссылками-кандидатами (CDN version.json — основной источник, GitHub —
                // резерв). Загрузка идёт по всей цепочке источников с учётом выбранного
                // пользователем предпочтения; без подтверждённого хеша обновление не
                // выполняется (fail-closed — проверяется внутри DownloadAndRunSetupUpdateAsync).
                var updateInfo = await updateSvc.CheckForUpdateAsync();

                // Тот же «Ход операции», что у загрузки клиента: раньше обновление лаунчера
                // шло только строками журнала, и окно полминуты выглядело замершим.
                if (both)
                {
                    var next = _availableVersions.FirstOrDefault(v => v.IsLatest);
                    var installed = ReadInstalledClientVersion();
                    if (updateInfo is not { HasUpdate: true, LatestVersion: { } latest } || next == null ||
                        !DownloadValidator.IsValidSha256(next.ExpectedSha256) || installed == null ||
                        !VersionComparer.IsNewer(next.Version, installed))
                    {
                        AddLog(Tr("План обновления изменился. Проверьте версии ещё раз."));
                        return;
                    }
                    if (MessageBox.Show(this, Tr($"Сначала лаунчер {latest}, после перезапуска клиент {next.Version}. Продолжить?"),
                        Tr("Обновить всё"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                    new UpdateContinuation(latest, next.Version, next.ExpectedSha256!, DateTime.UtcNow).Write(ContinuationFile);
                }
                btnUpdateAll.Visibility = Visibility.Collapsed;
                SetOperationStage(1); // Загрузка
                progressDownload.Value = 0;
                txtDownloadStatus.Text = "Скачивание обновления лаунчера...";

                var result = await updateSvc.DownloadAndRunSetupUpdateAsync(updateInfo,
                    // Колбэк приходит с потока пула — маршалим сами, без ожидания отрисовки.
                    (received, total) =>
                    {
                        if (total is > 0)
                        {
                            int percent = (int)((double)received / total.Value * 100);
                            Dispatcher.BeginInvoke(() =>
                            {
                                progressDownload.Value = percent;
                                txtDownloadStatus.Text = $"Обновление лаунчера: {percent}%";
                            });
                        }
                    });

                if (result)
                {
                    handoff = true;
                    // Установщик запущен в режиме самообновления: он дождётся завершения
                    // этого процесса, заменит exe и перезапустит лаунчер.
                    progressDownload.Value = 100;
                    SetOperationStage(4); // Проверка пройдена, дальше ставит установщик
                    txtDownloadStatus.Text = "Установка обновления, лаунчер перезапустится...";
                    AddLog("✅ Установщик обновления запущен. Лаунчер перезапустится через несколько секунд...");
                    await Task.Delay(500);
                    ExitApplication();
                }
                else
                {
                    ResetUpdateProgress("Обновление лаунчера не выполнено");
                    AddLog("❌ Обновление не выполнено — подробности выше в журнале");
                }
            }
            catch (Exception ex)
            {
                ResetUpdateProgress("Обновление лаунчера не выполнено");
                AddLog($"❌ Ошибка: {ex.Message}");
            }
            finally
            {
                if (both && !handoff) UpdateContinuation.Consume(ContinuationFile);
                if (IsLoaded)
                    btnInstallUpdate.Visibility = Visibility.Visible;
            }
        }

        private void ResetUpdateProgress(string status)
        {
            SetOperationStage(0);
            progressDownload.Value = 0;
            txtDownloadStatus.Text = status;
        }
    }
}
