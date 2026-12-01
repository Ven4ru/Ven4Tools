using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Ven4Tools.Services;

namespace Ven4Tools.ViewModels
{
    public sealed partial class SystemViewModel
    {
        private bool _isCheckingUpdates;
        public bool IsCheckingUpdates
        {
            get => _isCheckingUpdates;
            private set { if (SetField(ref _isCheckingUpdates, value)) CheckUpdatesCommand.RaiseCanExecuteChanged(); }
        }

        private string _updatesLogText = "Нажмите «Проверить обновления» для проверки...";
        public string UpdatesLogText { get => _updatesLogText; private set => SetField(ref _updatesLogText, value); }

        private async Task RunCheckUpdatesAsync()
        {
            if (IsCheckingUpdates || Views.UiGuards.WarnIfOffline()) return;

            IsCheckingUpdates = true;
            UpdatesLogText = "⏳ Проверка...";
            try
            {
                // Тот же источник, что у «Обзора», уведомления и «Установленных»: число везде одно.
                // Сбой winget (любой код ошибки без таблицы) — «не проверено», а не «всё актуально».
                bool checkedOk = await AvailableUpdates.RefreshAsync();
                int count = AvailableUpdates.Count;
                if (!checkedOk)
                {
                    UpdatesLogText = "⚠ Не удалось проверить обновления: winget не найден или не ответил";
                    AppLogger.Write("⚠ Проверка обновлений winget не выполнена: winget не отработал");
                }
                else if (count > 0)
                {
                    var lines = AvailableUpdates.Entries.Select(e => $"{e.Name}: {e.Version} → {e.Available}").ToList();
                    int unreadable = AvailableUpdates.UnreadableCount;
                    if (unreadable > 0) lines.Add($"… и ещё: {unreadable}");
                    UpdatesLogText = $"🔔 Доступно обновлений: {count}\n\n" + string.Join("\n", lines);
                    AppLogger.Write($"🔔 Доступно обновлений winget: {count}");
                }
                else
                {
                    UpdatesLogText = "✅ Все установленные приложения актуальны";
                    AppLogger.Write("✅ Обновлений winget не найдено");
                }
            }
            catch (Exception ex)
            {
                UpdatesLogText = $"❌ Ошибка: {ex.Message}";
                AppLogger.Write($"❌ Ошибка проверки обновлений: {ex.Message}");
            }
            finally
            {
                IsCheckingUpdates = false;
            }
        }

        // Тонкая обёртка над общим Ven4Tools.Shared.WingetOutputParser.ParseUpgradeTableRows
        // (та же петля раньше была продублирована здесь, в UpdateBackgroundService
        // клиента и в UpdateBackgroundService лаунчера) — оставлена под прежним именем/
        // сигнатурой, т.к. на неё завязаны существующие юнит-тесты этого класса.
        internal static List<string> ParseUpgradableRows(string raw) =>
            Ven4Tools.Shared.WingetOutputParser.ParseUpgradeTableRows(raw);
    }
}
