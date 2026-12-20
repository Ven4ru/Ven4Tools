// Services/LauncherEdition.cs
using System;

namespace Ven4Tools.Launcher.Services
{
    /// <summary>
    /// Редакция сборки лаунчера: обычная или «для Windows 10 без обновлений».
    ///
    /// Всё на .NET 10 по умолчанию собирается с флагом CET_COMPAT, и на Windows 10
    /// 20H1–22H2 без обновлений (сборки 19041–19045 с UBR ниже 6456) такой процесс
    /// падает при старте («Your Windows doesn't fully support CET», 0x80131506).
    /// Сборка редакции (-p:Ven4Legacy=true, см. csproj) — лаунчер без CET_COMPAT,
    /// который запускается на любой Windows 10 и сам решает, какой клиент ставить:
    ///   * Windows в порядке (<see cref="WindowsCetSupport"/>) — обычный клиент по
    ///     обычному манифесту cdn.ven4tools.ru/version.json;
    ///   * Windows без нужного обновления — сначала предлагает обновить Windows, а если
    ///     человек отказался или обновление не встало — клиент без CET по манифесту
    ///     редакции cdn.ven4tools.ru/legacy/version.json.
    /// Сам лаунчер редакции обновляется только по манифесту редакции. Релизы GitHub в
    /// редакции не используются вовсе: она публикуется только на CDN и зеркале.
    /// Обычная сборка ведёт себя ровно как раньше: оба адреса манифеста — обычный.
    ///
    /// Флаг — static readonly, а не const: иначе ветки обычной сборки стали бы
    /// «недостижимым кодом» (предупреждение CS0162) в сборке редакции и наоборот.
    /// Русские строки, зависящие от редакции, пишутся в обычном коде (if по флагу),
    /// не под #if — иначе их не увидит сборщик языкового пакета.
    /// </summary>
    internal static class LauncherEdition
    {
#if VEN4_WIN10_LEGACY
        public static readonly bool IsWin10Legacy = true;
#else
        public static readonly bool IsWin10Legacy = false;
#endif

        public const string RegularManifestUrl = "https://cdn.ven4tools.ru/version.json";
        public const string LegacyManifestUrl = "https://cdn.ven4tools.ru/legacy/version.json";

        /// <summary>Манифест, по которому обновляется сам лаунчер.</summary>
        public static string LauncherManifestUrl => IsWin10Legacy ? LegacyManifestUrl : RegularManifestUrl;

        /// <summary>
        /// Ставить ли клиент без CET. Только в сборке редакции и только пока Windows
        /// без нужного обновления; проверяется каждый раз — после обновления Windows и
        /// перезагрузки тот же лаунчер переходит на обычный клиент.
        /// </summary>
        public static bool ClientUsesLegacyBuild => IsWin10Legacy && WindowsCetSupport.CurrentNeedsWorkaround();

        /// <summary>Манифест, по которому ставится и обновляется клиент.</summary>
        public static string ClientManifestUrl => ClientUsesLegacyBuild ? LegacyManifestUrl : RegularManifestUrl;

        /// <summary>Брать ли что-либо с GitHub (список релизов, резервные ссылки) — только обычная сборка.</summary>
        public static bool UsesGitHubReleases => !IsWin10Legacy;

        /// <summary>Файл наибольшего принятого manifest_seq для данного манифеста.</summary>
        internal static string ManifestSequenceFileNameFor(string manifestUrl) =>
            string.Equals(manifestUrl, LegacyManifestUrl, StringComparison.OrdinalIgnoreCase)
                ? "version-manifest-seq-win10legacy.txt"
                : "version-manifest-seq.txt";
    }
}
