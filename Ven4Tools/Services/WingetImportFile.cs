using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Ven4Tools.Services
{
    /// <summary>Список пакетов из файла <c>winget export</c>: нужен, чтобы подвести итог импорта по факту.</summary>
    internal static class WingetImportFile
    {
        internal sealed record Package(string Id, string Source, string? Version = null);

        public static IReadOnlyList<Package> Read(string path)
        {
            try { return Parse(File.ReadAllText(path)); }
            catch (Exception ex)
            {
                AppLogger.Write($"[WingetImportFile] Список пакетов не прочитан: {ex.Message}");
                return Array.Empty<Package>();
            }
        }

        internal static IReadOnlyList<Package> Parse(string json)
        {
            var result = new List<Package>();
            if (JObject.Parse(json)["Sources"] is not JArray sources) return result;
            foreach (var source in sources.OfType<JObject>())
            {
                string name = (string?)source.SelectToken("SourceDetails.Name") ?? "winget";
                foreach (var package in (source["Packages"] as JArray ?? new JArray()).OfType<JObject>())
                    if ((string?)package["PackageIdentifier"] is { Length: > 0 } id
                        && !result.Any(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
                        result.Add(new Package(id, name, (string?)package["Version"]));
            }
            return result;
        }

        /// <summary>Общий предел импорта: полтора часа на каждые десять пакетов, но не больше двенадцати часов.</summary>
        internal static TimeSpan HardLimit(int packages) =>
            TimeSpan.FromMinutes(Math.Min(720, InstallationService.WingetHardLimit.TotalMinutes * Math.Max(1, (packages + 9) / 10)));
    }
}
