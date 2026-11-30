using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using Ven4Tools.Models;

namespace Ven4Tools.Services
{
    /// <summary>
    /// Проверка того, что приходит из чужого файла настроек и решает, ОТКУДА ставить программу.
    /// Правила те же, что при ручном добавлении: запись собирается заново только из разрешённых
    /// полей, всё остальное (ссылки, локальные файлы, ключи установки) не переносится.
    /// </summary>
    internal static class SettingsImportFilter
    {
        /// <summary>Больше записей в окне подтверждения не прочитать, а непоказанное переносить нельзя.</summary>
        public const int MaxSources = 30;

        private const int MaxNameLength = 100;

        /// <summary>
        /// Программы, добавленные вручную из winget и Chocolatey. Локальные установщики не
        /// переносятся: их SHA256 снят с файла на другом компьютере.
        /// </summary>
        /// <param name="isCatalogId">Id занят программой каталога: запись подменила бы её источник.</param>
        public static List<AppInfo> UserApps(string json, Func<string, bool> isCatalogId, List<string> rejected)
        {
            var result = new List<AppInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var app in JsonConvert.DeserializeObject<List<AppInfo?>>(json) ?? new())
            {
                if (app == null) continue;
                var clean = CleanUserApp(app, out string reason);
                if (clean != null && isCatalogId(clean.Id)) (clean, reason) = (null, "идентификатор занят программой каталога");
                if (clean != null && !seen.Add(clean.Id)) continue;
                if (clean == null) rejected.Add($"{CleanName(app.DisplayName, app.Id)}: {reason}");
                else result.Add(clean);
            }
            return result;
        }

        /// <summary>Запись переносится на другой компьютер (для экспорта) — то же правило, что при импорте.</summary>
        public static bool IsTransferable(AppInfo app) => CleanUserApp(app, out _) != null;

        private static AppInfo? CleanUserApp(AppInfo app, out string reason)
        {
            reason = "";
            if (!string.IsNullOrEmpty(app.LocalInstallerPath))
            {
                reason = "локальный установщик, файл остался на другом компьютере";
                return null;
            }

            // Те же две записи, что создают подсказки поиска: «Publisher.App» и «User.пакет».
            if (!string.IsNullOrEmpty(app.ChocoId))
            {
                if (CommandLineGuard.ValidateId(app.ChocoId) && string.IsNullOrEmpty(app.AlternativeId) && app.Id == "User." + app.ChocoId)
                    return new AppInfo
                    {
                        Id = app.Id, DisplayName = CleanName(app.DisplayName, app.ChocoId),
                        Category = AppCategory.Другое, ChocoId = app.ChocoId, IsUserAdded = true
                    };
                reason = "недопустимый пакет Chocolatey";
                return null;
            }

            // Id каталога winget — всегда «издатель.программа» либо код магазина: короткий Id
            // без точки мог бы совпасть с Id программы каталога.
            string id = app.Id ?? "";
            if (CommandLineGuard.ValidateId(id) && app.AlternativeId == id
                && !id.StartsWith("User.", StringComparison.OrdinalIgnoreCase)
                && (id.Contains('.') || AvailabilityChecker.IsStoreId(id)))
                return new AppInfo
                {
                    Id = id, DisplayName = CleanName(app.DisplayName, id),
                    Category = AppCategory.Другое, AlternativeId = id, IsUserAdded = true, SilentArgs = ""
                };
            reason = "недопустимый Winget ID";
            return null;
        }

        /// <summary>Альтернативные источники: Winget ID и ссылка — по проверкам окна «Альтернативный источник».</summary>
        public static Dictionary<string, AlternativeSource> Alternatives(string json, List<string> rejected)
        {
            var result = new Dictionary<string, AlternativeSource>();
            foreach (var (appId, source) in JsonConvert.DeserializeObject<Dictionary<string, AlternativeSource?>>(json) ?? new())
            {
                if (source == null || !CommandLineGuard.ValidateId(appId)) continue;
                var clean = new AlternativeSource();
                if (!string.IsNullOrEmpty(source.WingetId))
                {
                    if (CommandLineGuard.ValidateId(source.WingetId)) clean.WingetId = source.WingetId;
                    else rejected.Add($"{appId}: недопустимый Winget ID");
                }
                if (!string.IsNullOrEmpty(source.Url))
                {
                    // Uri прощает пробелы и переводы строк, а в подтверждении они прятали бы адрес.
                    if (source.Url.Length <= 500 && source.Url.All(c => c > ' ' && c < 127)
                        && DownloadValidator.ValidateUrl(source.Url)) clean.Url = source.Url;
                    else rejected.Add($"{appId}: недопустимая ссылка");
                }
                if (clean.WingetId != null || clean.Url != null) result[appId] = clean;
            }
            return result;
        }

        /// <summary>Скрытые программы: только допустимые идентификаторы.</summary>
        public static List<string> Hidden(string json) =>
            (JsonConvert.DeserializeObject<List<string?>>(json) ?? new())
                .OfType<string>().Where(CommandLineGuard.ValidateId).Distinct().ToList();

        /// <summary>Пропущенные обновления: Id программы и версия.</summary>
        public static Dictionary<string, string> IgnoredUpdates(string json) =>
            (JsonConvert.DeserializeObject<Dictionary<string, string?>>(json) ?? new())
                .Where(p => CommandLineGuard.ValidateId(p.Key) && !string.IsNullOrWhiteSpace(p.Value) && p.Value!.Length <= 200)
                .ToDictionary(p => p.Key, p => p.Value!);

        // Имя показывается в подтверждении: переводы строк, невидимые знаки (в том числе
        // разворот текста) и длина не должны прятать остальное.
        private static string CleanName(string? name, string? fallback)
        {
            string clean = Visible(name);
            if (clean.Length == 0) clean = Visible(fallback);
            return clean.Length > MaxNameLength ? clean.Substring(0, MaxNameLength) : clean;

            static string Visible(string? text) => new string((text ?? "").Where(c =>
                !char.IsControl(c) && char.GetUnicodeCategory(c) is not (UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)).ToArray()).Trim();
        }
    }
}
