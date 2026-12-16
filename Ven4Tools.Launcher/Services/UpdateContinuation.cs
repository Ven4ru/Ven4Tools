using System;
using System.IO;
using System.Text.Json;

namespace Ven4Tools.Launcher.Services;

// Сохраняем только согласованные версии и хеш. Пути и ссылки повторно получаем из текущей конфигурации.
internal sealed record UpdateContinuation(string Launcher, string Client, string Hash, DateTime CreatedUtc)
{
    internal bool Matches(string current, string target, string? hash, DateTime now) =>
        current == Launcher && Client == target && DownloadValidator.IsValidSha256(Hash) &&
        string.Equals(Hash, hash, StringComparison.OrdinalIgnoreCase) &&
        CreatedUtc <= now && now - CreatedUtc < TimeSpan.FromHours(2);

    internal void Write(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, JsonSerializer.Serialize(this));
    }

    internal static UpdateContinuation? Consume(string file)
    {
        try
        {
            if (!File.Exists(file) || new FileInfo(file).Length > 4096) return null;
            var raw = File.ReadAllText(file);
            File.Delete(file);
            return JsonSerializer.Deserialize<UpdateContinuation>(raw);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}
