using System;
using Newtonsoft.Json;

namespace Ven4Tools.Models
{
    public class HistoryEntry
    {
        /// <summary>Источник записи об обновлении установленной программы.</summary>
        public const string UpgradeSource = "winget-upgrade";
        /// <summary>Источник записи об установке из импортированного списка.</summary>
        public const string ImportSource = "winget-import";
        /// <summary>Начало AppId у программы, которой нет в каталоге: переустановить её отсюда нельзя.</summary>
        public const string WingetOnlyPrefix = "winget:";

        [JsonProperty("sessionId", NullValueHandling = NullValueHandling.Ignore)]
        public string? SessionId { get; set; }

        [JsonProperty("appId")]
        public string AppId { get; set; } = "";

        [JsonProperty("appName")]
        public string AppName { get; set; } = "";

        [JsonProperty("source")]
        public string Source { get; set; } = "winget";

        [JsonProperty("category")]
        public string Category { get; set; } = "";

        [JsonProperty("installedAt")]
        public DateTime InstalledAt { get; set; } = DateTime.Now;

        [JsonProperty("success")]
        public bool Success { get; set; }

        [JsonIgnore]
        public string SourceLabel => Source switch
        {
            "winget" => "📦 Winget",
            "choco"  => "🍫 Chocolatey",
            "direct" => "🔗 Прямая ссылка",
            "cache"  => "🔌 Кэш",
            "local"  => "📁 Локальный установщик",
            "all-sources" => "🔀 Все источники",
            UpgradeSource => "⬆ Обновление",
            ImportSource  => "📥 Импорт списка",
            _        => Source
        };

        [JsonIgnore]
        public string DateLabel => InstalledAt.ToString("dd.MM.yyyy HH:mm");

        /// <summary>
        /// Кнопка «Переустановить»: записи датчиков и программ не из каталога раньше всегда
        /// отвечали «не найдено в каталоге».
        /// </summary>
        [JsonIgnore]
        public bool CanReinstall => AppId is not ("pawnio" or "presentmon")
            && AppId?.StartsWith(WingetOnlyPrefix, StringComparison.Ordinal) != true;

        [JsonIgnore]
        public string StatusIcon => Success ? "✅" : "❌";

        [JsonIgnore]
        // Слово занимает в строке списка место одной ширины (шрифт моноширинный), чтобы
        // названия программ шли ровным столбцом на обоих языках.
        public string ActionVerb => Tr(!Success ? "не удалось" : Source == UpgradeSource ? "обновлено" : "установлено").PadRight(12);
    }
}
