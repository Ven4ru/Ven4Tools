using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Ven4Tools.Services;
using Ven4Tools.Shared;

namespace Ven4Tools.ViewModels
{
    public sealed partial class OfficeViewModel
    {
        // ── Установка ─────────────────────────────────────────────────────────

        private async Task RunInstallAsync()
        {
            if (IsInstalling || IsDownloading) return;

            if (_downloadedFilePath == null || !File.Exists(_downloadedFilePath))
            {
                AppLogger.Write("⚠️ Файл установщика не найден — скачайте снова.");
                HasDownloadedInstaller = false;
                return;
            }

            // Установка Office — такая же длительная установка с повышением прав, как
            // и установка приложений каталога, поэтому она обязана делить общий признак
            // занятости: иначе каталог считает, что установок нет, и запускает вторую
            // параллельно (два установщика Windows одновременно + переключение региона
            // системы у этой вкладки), а шапка показывает «Нет активных задач».
            if (Views.UiGuards.WarnIfInstallBusy()) return;

            string installerPath = _downloadedFilePath;

            var (displayName, productId) = GetSelectedVersion();

            IsInstalling = true;
            HasDownloadedInstaller = false;
            CancelEnabled = true;
            CancelVisible = true;

            _cancellationTokenSource = new CancellationTokenSource();
            var token = _cancellationTokenSource.Token;
            bool regionChanged = false;

            SetProgress(true, "⏳ Подготовка установки...", 0, "");
            AppLogger.Write($"\n🚀 Установка {displayName}...");

            // Объявлен вне try: finally обязан закрыть хендл и в ветках исключений
            // (отказ в UAC, отмена, сбой смены региона) — иначе файл остаётся
            // заблокированным до сборки мусора и повторное скачивание его не удалит.
            FileStream? installerHandle = null;

            await InstallationService.InstallSemaphore.WaitAsync();
            try
            {
                // Шаг 1: подпись установщика. Не подтверждена — дальше не идём.
                if (!TryOpenVerifiedInstaller(installerPath, ref installerHandle)) return;

                // Шаг 2: регион Windows на время загрузки установщиком.
                if (!SaveRegion())
                {
                    // Регион не меняли — откатывать нечего, regionChanged остаётся false.
                    SetProgress(true, "❌ Ошибка установки", 0, "");
                    MessageBox.Show("Не удалось сохранить текущий регион Windows, поэтому установка Office остановлена: без этой записи регион нельзя было бы вернуть после сбоя. Подробности — в журнале.",
                        "Office", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                regionChanged = true; // до SetRegionUS — чтобы finally откатил даже при исключении внутри
                SetRegionUS();
                AppLogger.Write("🌎 Регион переключён на US (GeoID: 244, CountryCode: US)");

                SetPhase("🚀 Запуск установщика...");
                var existingPids = GetC2RProcessPids();

                // Шаг 3: запуск установщика с повышением прав. Ненулевой код — сбой, выходим.
                if (!await RunBootstrapperAsync(installerPath, installerHandle!, token)) return;

                token.ThrowIfCancellationRequested();

                // Шаг 4: ожидание и наблюдение за самой установкой Office.
                await MonitorOfficeSetupAsync(existingPids, token);

                token.ThrowIfCancellationRequested();

                // Шаг 5: итог.
                bool regionBack = RestoreRegion();
                regionChanged = false;
                string regionNote = regionBack
                    ? "Регион восстановлен"
                    : "Регион Windows вернулся не полностью, клиент повторит при следующем запуске";

                // Процесс C2R мог не найтись или не дождаться конца — «установлен» говорим
                // только по тому, что видно в системе.
                RefreshInstalledOfficeState();
                if (IsProductInstalled(InstalledOffice, productId))
                {
                    AppLogger.Write("✅ Установка завершена");
                    SetProgress(true, "✅ Офис установлен!", 100, regionNote);

                    if (!SaveInstaller)
                    {
                        TryDeleteDownloadedInstaller();
                    }
                }
                else
                {
                    AppLogger.Write($"⚠️ {displayName} в системе не найден — установка не подтверждена, установщик сохранён");
                    SetProgress(true, "⚠️ Установка не подтверждена", 0,
                        "Выбранный Office в системе не найден. Если установщик Office ещё работает, дождитесь его завершения.");
                }
            }
            catch (OperationCanceledException)
            {
                AppLogger.Write("⏹️ Установка отменена");
                SetProgress(true, "⏹️ Отменено", 0, "");
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                // ERROR_CANCELLED: пользователь ответил «Нет» в окне UAC — это его
                // решение, а не сбой установки.
                AppLogger.Write("⏹️ Установка отменена: запрос прав администратора отклонён");
                SetProgress(true, "⏹️ Отменено", 0, "Запрос прав администратора отклонён");
            }
            catch (Exception ex)
            {
                AppLogger.Write($"❌ Ошибка установки: {ex.Message}");
                SetProgress(true, "❌ Ошибка установки", 0, "");
                MessageBox.Show("Не удалось установить Office. Попробуйте ещё раз или установите вручную.",
                    "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                installerHandle?.Dispose();
                InstallationService.InstallSemaphore.Release();

                if (regionChanged)
                {
                    if (RestoreRegion())
                        AppLogger.Write("🔁 Регион восстановлен (аварийный сброс)");
                }
                _cancellationTokenSource?.Dispose();
                _cancellationTokenSource = null;
                RefreshInstalledOfficeState();
                // `?.` — см. комментарий у SetProgress в OfficeViewModel.cs
                Application.Current?.Dispatcher.Invoke(() =>
                {
                    IsInstalling = false;
                    CancelEnabled = false;
                    // Сбой внутри наблюдения оставлял полосу в режиме «бегущей».
                    ProgressIndeterminate = false;
                    // Версию или язык переключили во время установки — оставшийся
                    // установщик уже не для выбранного, повторно его не предлагаем.
                    if (_downloadedFilePath != null && !DownloadMatchesSelection())
                        TryDeleteDownloadedInstaller();
                    HasDownloadedInstaller = _downloadedFilePath != null && File.Exists(_downloadedFilePath);
                });
            }
        }

        /// <summary>
        /// Открывает установщик на чтение и проверяет подпись Microsoft. false — подпись
        /// не подтверждена: файл удалён, пользователю показано сообщение.
        /// </summary>
        /// <param name="installerHandle">
        /// Хендл записывается в переменную вызывающего сразу после открытия: её finally
        /// закроет файл, даже если проверка подписи бросит исключение.
        /// </param>
        private bool TryOpenVerifiedInstaller(string installerPath, ref FileStream? installerHandle)
        {
            SetPhase("🔐 Проверка подлинности установщика...");

            // FileShare.Read держим открытым от проверки подписи до запуска
            // установщика — запрещает подмену файла другим процессом того же
            // пользователя в этом окне (TOCTOU), как в лаунчере
            // (MainWindow.Components.MicrosoftInstallers.cs, DownloadVerifyAndRunElevatedAsync). Хендл
            // закрывается явно (не using var на весь блок), чтобы не держать
            // файл заблокированным для удаления в ветке отказа проверки ниже.
            installerHandle = new FileStream(installerPath, FileMode.Open, FileAccess.Read, FileShare.Read);

            if (!AuthenticodeVerifier.IsSignedByMicrosoft(installerPath, out string signatureError))
            {
                installerHandle.Dispose();
                AppLogger.Write("❌ Не удалось подтвердить подлинность установщика Microsoft — скачайте заново");
                AppLogger.Write($"   Причина: {signatureError}");
                TryDeleteDownloadedInstaller();
                SetProgress(true, "❌ Подлинность не подтверждена", 0, "Скачайте установщик заново.");
                MessageBox.Show("Не удалось подтвердить подлинность установщика Microsoft — скачайте заново.",
                    "Проверка установщика", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            AppLogger.Write("✅ Подпись установщика Microsoft подтверждена");
            return true;
        }

        /// <summary>
        /// Запускает установщик с повышением прав и ждёт его завершения. false — установщик
        /// завершился с ненулевым кодом (причина уже записана и показана).
        /// </summary>
        private async Task<bool> RunBootstrapperAsync(string installerPath, FileStream installerHandle, CancellationToken token)
        {
            // Последняя точка, где отмена ещё безопасна: если пользователь нажал
            // «Отмена» на этапе проверки подписи — прерываемся ДО запуска установщика
            // (регион восстановит finally). После Process.Start отмена уже недоступна.
            token.ThrowIfCancellationRequested();

            using var bootstrapper = System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo
                {
                    FileName        = installerPath,
                    UseShellExecute = true,
                    Verb            = "runas"
                });
            // ShellExecuteEx уже открыл/запустил файл к моменту возврата
            // из Process.Start — хендл-защита от подмены больше не нужна.
            installerHandle.Dispose();

            if (bootstrapper != null)
            {
                // M3: elevated-процесс установщика уже запущен — реальную установку
                // отменить нельзя (регион будет восстановлен только после её завершения).
                // Прячем «Отмена», чтобы UI не обещал невозможного.
                // `?.` — см. комментарий у SetProgress в OfficeViewModel.cs
                Application.Current?.Dispatcher.Invoke(() =>
                {
                    CancelEnabled = false;
                    CancelVisible = false;
                });
                SetPhase("⚙️ Установка Office запущена — отменить нельзя, дождитесь завершения");

                await bootstrapper.WaitForExitAsync(token);
                if (bootstrapper.ExitCode != 0)
                {
                    AppLogger.Write($"❌ Установщик завершился с кодом {bootstrapper.ExitCode}");
                    AppLogger.Write("   Вероятная причина: серверы загрузки Microsoft недоступны из вашей сети.");
                    AppLogger.Write("   Повторите установку позже или из другой сети.");
                    SetProgress(true, $"❌ Сбой установки (код {bootstrapper.ExitCode})", 0,
                        "Серверы загрузки Microsoft могут быть недоступны. Повторите позже или из другой сети.");
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Ждёт появления процесса установки Office (C2R), которого не было до запуска, и
        /// наблюдает за ним до завершения.
        /// </summary>
        private async Task MonitorOfficeSetupAsync(HashSet<int> existingPids, CancellationToken token)
        {
            SetPhase("⚙️ Установка Office... не закрывайте приложение");
            AppLogger.Write("⏳ Ожидаем запуск C2R-установщика...");

            using var installProc = await WaitForC2RProcess(existingPids, TimeSpan.FromMinutes(3), token);

            if (installProc == null)
            {
                AppLogger.Write("⚠️ Процесс установки не обнаружен — возможно Office уже установлен или завершился мгновенно");
            }
            else
            {
                AppLogger.Write($"🔍 Мониторинг: {installProc.ProcessName} (PID {installProc.Id})");
                SetProgress(true, "⚙️ Установка Office...", 0, "Идёт установка, пожалуйста подождите...");
                ProgressIndeterminate = true;
                await MonitorInstallation(installProc, token);
                ProgressIndeterminate = false;
            }
        }

        private void TryDeleteDownloadedInstaller()
        {
            if (_downloadedFilePath == null)
                return;

            try { File.Delete(_downloadedFilePath); } catch { }
            _downloadedFilePath = null;
        }

        // ── Помощники для процессов C2R ───────────────────────────────────────

        private static HashSet<int> GetC2RProcessPids()
        {
            var names = new[] { "officec2rclient", "OfficeClickToRun" };
            var pids  = new HashSet<int>();
            foreach (var name in names)
                foreach (var p in System.Diagnostics.Process.GetProcessesByName(name))
                    using (p) pids.Add(p.Id);
            return pids;
        }

        private static async Task<System.Diagnostics.Process?> WaitForC2RProcess(
            HashSet<int> existingPids, TimeSpan timeout, CancellationToken token)
        {
            var deadline = DateTime.UtcNow + timeout;
            var names    = new[] { "officec2rclient", "OfficeClickToRun" };

            while (DateTime.UtcNow < deadline && !token.IsCancellationRequested)
            {
                foreach (var name in names)
                {
                    // Найденный процесс возвращаем (его освобождает вызывающий),
                    // остальные снимки процессов освобождаем сразу — включая те,
                    // что идут в массиве ПОСЛЕ найденного совпадения: ранний return
                    // прямо из внутреннего foreach (как было раньше) оставлял их
                    // висеть до финализатора, если тот же вызов GetProcessesByName
                    // вернул больше одного снимка.
                    System.Diagnostics.Process? match = null;
                    foreach (var p in System.Diagnostics.Process.GetProcessesByName(name))
                    {
                        if (match == null && !existingPids.Contains(p.Id))
                            match = p;
                        else
                            p.Dispose();
                    }
                    if (match != null) return match;
                }

                await Task.Delay(2000, token);
            }
            return null;
        }

        private async Task MonitorInstallation(System.Diagnostics.Process proc, CancellationToken token)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(60);
            var elapsed  = System.Diagnostics.Stopwatch.StartNew();

            while (!proc.HasExited && DateTime.UtcNow < deadline && !token.IsCancellationRequested)
            {
                await Task.Delay(5000, token);
                // Установщик Office в конце показывает окно «Готово!» и не завершается,
                // пока его не закроют, — а регион восстанавливается только после этого.
                // Без подсказки вкладка минутами писала «Установка идёт» при уже
                // установленном Office (замечено при проверке замены Office).
                SetDetail($"Установка идёт {elapsed.Elapsed:mm\\:ss}... Когда установщик Office покажет «Готово!», " +
                          "нажмите в его окне «Закрыть» — регион Windows вернётся сразу после этого.");
            }

            if (!proc.HasExited)
                AppLogger.Write("⚠️ Таймаут ожидания — продолжаем без подтверждения");
        }
    }
}
