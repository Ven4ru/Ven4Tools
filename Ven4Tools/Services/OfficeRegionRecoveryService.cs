using System;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Newtonsoft.Json;
using Ven4Tools.Helpers;

namespace Ven4Tools.Services
{
    /// <summary>
    /// Persistent-маркер исходного региона Windows/Office и его восстановление.
    ///
    /// Вкладка «Office» на время загрузки установщика подменяет регион пользователя
    /// (HKCU\Control Panel\International\Geo и Office CountryCode) и возвращает его
    /// обратно в finally. Маркер на диске — страховка на случай, когда finally не
    /// отработал: hard-kill, обрыв питания, падение процесса.
    ///
    /// Логика вынесена из code-behind вкладки намеренно: раньше восстановление
    /// вызывалось только из конструктора OfficeTab, а вкладка создаётся ЛЕНИВО —
    /// при первом переходе на неё. То есть страховка срабатывала лишь если
    /// пользователь снова открывал именно ту вкладку, на которой всё сломалось;
    /// без интернета кнопка вкладки вообще скрыта, и подменённый регион оставался
    /// в системе бессрочно. Теперь восстановление выполняется при старте клиента.
    /// </summary>
    public static class OfficeRegionRecoveryService
    {
        private const string OfficeEcsKey = @"Software\Microsoft\Office\16.0\Common\ExperimentConfigs\Ecs";
        private const string GeoKey = @"Control Panel\International\Geo";

        public static readonly string BackupPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Ven4Tools", "region_backup.json");

        /// <summary>Модель маркера (region_backup.json). Поля могут быть null.</summary>
        public sealed class RegionBackup
        {
            public string? OfficeCC  { get; set; }
            public string? GeoName   { get; set; }
            public string? GeoNation { get; set; }
        }

        private static readonly IThemeRegistry _registry = new WindowsThemeRegistry();

        /// <summary>Итог возврата региона: маркера нет, вернули всё, вернули не всё.</summary>
        public enum RestoreResult { NoMarker, Restored, Partial }

        /// <summary>
        /// Читает текущий регион и сохраняет его на диск ДО подмены. Запись атомарная
        /// (temp+rename): именно этот маркер должен пережить hard-kill, а обрыв посреди
        /// голого WriteAllText оставил бы битый файл и лишил бы восстановление смысла.
        /// </summary>
        /// <returns>false — подменять регион нельзя: маркер не записан, прежний регион ещё
        /// не возвращён или текущие значения не прочитались.</returns>
        public static bool SaveCurrent() => SaveCurrent(BackupPath, _registry);

        internal static bool SaveCurrent(string path, IThemeRegistry registry)
        {
            try
            {
                // Маркер остался от прошлой установки: в реестре сейчас подменённый US, и новый
                // маркер записал бы его как «было». Сначала возвращаем; не вышло — не начинаем.
                if (File.Exists(path) && Restore(path, registry) == RestoreResult.Partial)
                {
                    AppLogger.Write("⚠️ Регион после прошлой установки Office ещё не возвращён — новая подмена не начата");
                    return false;
                }

                // Ошибка чтения — не «значения не было»: откат тогда удалил бы настоящее значение.
                var backup = new RegionBackup
                {
                    OfficeCC  = registry.Read(OfficeEcsKey, "CountryCode")?.Data.ToString(),
                    GeoName   = registry.Read(GeoKey, "Name")?.Data.ToString(),
                    GeoNation = registry.Read(GeoKey, "Nation")?.Data.ToString()
                };
                FileHelper.WriteAllTextAtomic(path, JsonConvert.SerializeObject(backup));
                return true;
            }
            catch (Exception ex) { AppLogger.Write($"⚠️ Сохранение маркера региона: {ex.Message}"); return false; }
        }

        /// <summary>Возвращает регион из маркера. Маркер удаляется только после полного возврата.</summary>
        public static RestoreResult Restore() => Restore(BackupPath, _registry);

        internal static RestoreResult Restore(string path, IThemeRegistry registry)
        {
            if (!File.Exists(path)) return RestoreResult.NoMarker;

            RegionBackup? backup;
            try { backup = JsonConvert.DeserializeObject<RegionBackup>(File.ReadAllText(path)); }
            catch (JsonException) { backup = null; }
            catch (Exception ex)
            {
                AppLogger.Write($"⚠️ Восстановление региона из маркера: {ex.Message}");
                return RestoreResult.Partial;
            }
            if (backup == null)
            {
                // Читать нечего и в следующий раз будет нечего: откладываем файл, чтобы он
                // не разбирался при каждом запуске.
                AppLogger.Write("⚠️ Маркер региона повреждён, вернуть регион по нему нельзя — проверьте регион в параметрах Windows");
                try { File.Move(path, path + ".bad", overwrite: true); } catch { }
                return RestoreResult.NoMarker;
            }

            bool restored = RestoreValue(registry, OfficeEcsKey, "CountryCode", backup.OfficeCC);
            restored &= RestoreValue(registry, GeoKey, "Name", backup.GeoName);
            restored &= RestoreValue(registry, GeoKey, "Nation", backup.GeoNation);
            if (!restored) return RestoreResult.Partial;

            try { File.Delete(path); }
            catch (Exception ex) { AppLogger.Write($"⚠️ Маркер региона не удалён: {ex.Message}"); }
            return RestoreResult.Restored;
        }

        private static bool RestoreValue(IThemeRegistry registry, string key, string name, string? value)
        {
            try
            {
                if (value == null) registry.Delete(key, name);
                else if (IsValidRegionValue(value)) registry.Write(key, name, RegistryValueKind.String, value);
                else AppLogger.Write($"Невалидное значение региона ({name}): {value}");
                return true;
            }
            catch (Exception ex)
            {
                AppLogger.Write($"⚠️ Восстановление региона ({name}): {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Восстанавливает регион из маркера, если он остался с прошлого сеанса.
        /// Возвращает true, если восстановление выполнялось. Best-effort — сбой не
        /// должен мешать старту приложения.
        /// </summary>
        public static bool Recover()
        {
            var result = Restore();
            if (result == RestoreResult.Restored)
                AppLogger.Write("🔁 Регион восстановлен после аварийного завершения предыдущей установки Office");
            else if (result == RestoreResult.Partial)
                AppLogger.Write("⚠️ Регион после установки Office вернулся не полностью — повторю при следующем запуске");
            return result != RestoreResult.NoMarker;
        }

        /// <summary>
        /// Валидация значений региона из маркера перед записью в реестр: файл лежит в
        /// user-writable папке, а клиент работает elevated. Допускаются только буквы,
        /// цифры, пробелы и безопасные разделители (включая формат Office CountryCode
        /// вида «std::wstring|US»). Максимальная длина — 100 символов.
        /// </summary>
        internal static bool IsValidRegionValue(string value)
        {
            return !string.IsNullOrEmpty(value)
                && value.Length <= 100
                && Regex.IsMatch(value, @"^[\w\s\-.,:|]+$");
        }
    }
}
