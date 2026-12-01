using System;
using System.Windows;
using Microsoft.Win32;
using Ven4Tools.Services;

namespace Ven4Tools.ViewModels
{
    public sealed partial class OfficeViewModel
    {
        // ── Отображение региона (читаем реестр напрямую — изменения видны сразу) ──

        private void UpdateRegionDisplay()
        {
            // `?.` — конструктор VM достижим из юнит-тестов, где Application.Current == null
            Application.Current?.Dispatcher.Invoke(() =>
            {
                // Windows GeoID — читаем прямо из реестра, чтобы изменения были видны сразу
                try
                {
                    using var geo = Registry.CurrentUser.OpenSubKey(@"Control Panel\International\Geo");
                    string? name   = geo?.GetValue("Name")?.ToString();
                    string? nation = geo?.GetValue("Nation")?.ToString();
                    RegionGeoText = (name, nation) switch
                    {
                        ({ } n, { } id) => $"{n} (GeoID: {id})",
                        ({ } n, _)      => n,
                        (_, { } id)     => $"GeoID: {id}",
                        _               => "недоступен"
                    };
                }
                catch { RegionGeoText = "ошибка чтения"; }

                // Office CountryCode
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey(
                        @"Software\Microsoft\Office\16.0\Common\ExperimentConfigs\Ecs");
                    string? raw = key?.GetValue("CountryCode")?.ToString();
                    RegionCCText = raw == null
                        ? "не задан"
                        : raw.StartsWith("std::wstring|") ? raw["std::wstring|".Length..] : raw;
                }
                catch { RegionCCText = "недоступен"; }
            });
        }

        // ── Сохранение / смена / восстановление региона ───────────────────────

        /// <summary>false — маркер «как было» не записан: без него сбой посреди установки
        /// оставил бы регион US навсегда, поэтому регион тогда не меняется. Чтение и маркер —
        /// в OfficeRegionRecoveryService: вкладка создаётся лениво, и восстановление при
        /// старте клиента не может жить в её конструкторе.</summary>
        private static bool SaveRegion() => OfficeRegionRecoveryService.SaveCurrent();

        // Восстановление региона из persistent-маркера при открытии вкладки.
        // Основной вызов теперь при старте клиента (App), здесь остаётся как страховка
        // на случай, если маркер появился уже после старта, и ради обновления полей UI.
        private void RecoverRegionFromBackup()
        {
            if (OfficeRegionRecoveryService.Recover())
                UpdateRegionDisplay();
        }

        private void SetRegionUS()
        {
            // Office ExperimentConfigs CountryCode
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(
                    @"Software\Microsoft\Office\16.0\Common\ExperimentConfigs\Ecs");
                key?.SetValue("CountryCode", "std::wstring|US", RegistryValueKind.String);
            }
            catch (Exception ex) { AppLogger.Write($"⚠️ Office CountryCode: {ex.Message}"); }

            // Windows GeoID (Name = код ISO-3166 alpha-2, Nation = числовой GeoID)
            try
            {
                using var geo = Registry.CurrentUser.OpenSubKey(@"Control Panel\International\Geo", writable: true);
                if (geo != null)
                {
                    geo.SetValue("Name",   "US",  RegistryValueKind.String);
                    geo.SetValue("Nation", "244", RegistryValueKind.String);
                }
                else
                    AppLogger.Write("⚠️ Control Panel\\International\\Geo — ключ не найден");
            }
            catch (Exception ex) { AppLogger.Write($"⚠️ Windows GeoID: {ex.Message}"); }

            UpdateRegionDisplay();
        }

        /// <summary>Возврат тем же путём, что и при старте клиента: маркер остаётся, если
        /// вернулось не всё, и попытка повторится при следующем запуске.</summary>
        private bool RestoreRegion()
        {
            bool restored = OfficeRegionRecoveryService.Restore() == OfficeRegionRecoveryService.RestoreResult.Restored;
            if (!restored)
                AppLogger.Write("⚠️ Регион после установки Office вернулся не полностью — повторю при следующем запуске");
            UpdateRegionDisplay();
            return restored;
        }
    }
}
