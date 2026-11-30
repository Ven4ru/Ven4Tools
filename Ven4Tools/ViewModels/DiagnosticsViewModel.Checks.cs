using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Ven4Tools.Services;

namespace Ven4Tools.ViewModels
{
    public sealed partial class DiagnosticsViewModel
    {
        private async Task RunDiskCheckAsync()
        {
            DiskRows = Array.Empty<DiagnosticsTextRow>();
            try
            {
                var disks = await SystemHealthService.GetDiskHealthAsync();
                if (disks.Count == 0)
                {
                    DiskRows = new[] { new DiagnosticsTextRow { Text = "Диски не найдены.", ForegroundKey = "TextSecondary" } };
                    return;
                }
                var rows = new List<DiagnosticsTextRow>();
                foreach (var disk in disks)
                {
                    if (disk.Health is DiskHealth.Warning or DiskHealth.Unhealthy) _lastRunHadCritical = true;
                    string icon = disk.Health switch
                    {
                        DiskHealth.Healthy => "🟢",
                        DiskHealth.Warning => "🟡",
                        DiskHealth.Unhealthy => "🔴",
                        _ => "⚪"
                    };
                    string label = disk.Health switch
                    {
                        DiskHealth.Healthy => "исправен",
                        DiskHealth.Warning => "предупреждение",
                        DiskHealth.Unhealthy => "неисправен",
                        _ => "неизвестно"
                    };
                    rows.Add(new DiagnosticsTextRow
                    {
                        Text = $"{icon} {disk.Name} — {label}",
                        ForegroundKey = "TextPrimary"
                    });
                }
                DiskRows = rows;
                int badDisks = disks.Count(d => d.Health is DiskHealth.Warning or DiskHealth.Unhealthy);
                if (badDisks > 0) _lastRunFindings.Add($"🔴 «Диски»: дисков с предупреждением Windows — {badDisks}");
            }
            catch (Exception ex)
            {
                AppLogger.Write(ex, "DiagnosticsViewModel.RunDiskCheckAsync");
                DiskRows = new[] { new DiagnosticsTextRow { Text = "Недоступно: не удалось получить состояние дисков.", ForegroundKey = "StatusWarning" } };
            }
        }

        private async Task RunWindowsUpdateCheckAsync()
        {
            WuRows = Array.Empty<DiagnosticsTextRow>();
            WuButtonsVisible = false;
            try
            {
                var failures = await SystemHealthService.GetWindowsUpdateFailuresAsync();
                if (failures.Count == 0)
                {
                    WuRows = new[] { new DiagnosticsTextRow { Text = "За последние 7 дней ошибок обновления Windows не найдено.", ForegroundKey = "StatusSuccess" } };
                    return;
                }

                _lastRunHadWarning = true;
                _lastRunFindings.Add($"🟡 «Ошибки Windows Update»: ошибок за 7 дней — {failures.Count}");
                WuRows = failures.Take(20)
                    .Select(f => new DiagnosticsTextRow { Text = $"🟡 {f.TimeCreated:g} — {f.Message}", ForegroundKey = "TextPrimary" })
                    .ToList();
                // Ошибки есть — предлагаем сразу перейти туда, где патчи можно
                // переустановить, не заставляя искать вкладку в меню вручную.
                WuButtonsVisible = true;
            }
            catch (Exception ex)
            {
                AppLogger.Write(ex, "DiagnosticsViewModel.RunWindowsUpdateCheckAsync");
                WuRows = new[] { new DiagnosticsTextRow { Text = "Недоступно: не удалось прочитать журнал Windows Update.", ForegroundKey = "StatusWarning" } };
            }
        }

        private async Task RunClearWuCacheAsync()
        {
            if (IsClearingWuCache) return;

            // Пока идёт операция с обновлениями (поиск, скачивание, установка), кэш
            // занят ею — сервис очистку откажет. Говорим об этом сразу, до вопроса.
            if (Services.WindowsUpdate.WindowsUpdateService.IsBusy || Services.WindowsUpdate.WindowsUpdateService.IsDownloadingInBackground)
            {
                ShowWuCacheBusy();
                return;
            }

            // Запускаются снова только те службы, что работали до очистки, —
            // обещать «перезапуск» всех нельзя.
            var confirm = MessageBox.Show(
                "Остановить службы обновления Windows и очистить кэш загрузки? Службы, которые работали, будут запущены снова.",
                "Подтверждение", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;

            IsClearingWuCache = true;
            try
            {
                await SystemHealthService.ClearWindowsUpdateCacheAsync();
                AppLogger.Write("🧹 Кэш Windows Update очищен");
                MessageBox.Show("✅ Кэш Windows Update очищен, службы перезапущены.", "Успех", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (InvalidOperationException ex)
            {
                // Сервис отказал: операция с обновлениями началась уже после вопроса.
                // Это не нехватка прав — совет «запустите от имени администратора» здесь неверен.
                AppLogger.Write($"❌ Ошибка очистки кэша Windows Update: {ex.Message}");
                ShowWuCacheBusy();
            }
            catch (Exception ex)
            {
                AppLogger.Write($"❌ Ошибка очистки кэша Windows Update: {ex.Message}");
                MessageBox.Show("Не удалось очистить кэш. Запустите приложение от имени администратора и попробуйте ещё раз.",
                    "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                IsClearingWuCache = false;
            }
        }

        private static void ShowWuCacheBusy() =>
            MessageBox.Show("Сейчас идёт установка (обновлений Windows или приложений). Дождитесь её завершения и повторите.",
                "Windows Update", MessageBoxButton.OK, MessageBoxImage.Information);

        private async Task RunHardwareEventsCheckAsync()
        {
            try
            {
                var summary = await SystemHealthService.GetHardwareEventsAsync();
                HardwareSummaryText =
                    $"Аппаратных ошибок (WHEA): {summary.WheaCount}. Сбоев видеодрайвера: {summary.DisplayDriverCrashCount}.";

                if (summary.RawEntries.Count > 0)
                {
                    HardwareRawText = string.Join(Environment.NewLine, summary.RawEntries);
                    HardwareRawVisible = true;
                }
                else
                {
                    HardwareRawVisible = false;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Write(ex, "DiagnosticsViewModel.RunHardwareEventsCheckAsync");
                HardwareSummaryText = "Недоступно: не удалось прочитать аппаратные события.";
            }
        }
    }
}
