using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Ven4Tools.Services;

internal sealed record Notice(DateTime Utc, string Title, string Body);

internal sealed class NoticeHistory(string path)
{
    internal static readonly NoticeHistory Default = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ven4Tools", "notices-v1.json"));
    private readonly object _gate = new();

    internal Notice[] Read()
    {
        lock (_gate)
        {
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length < 262144)
                    return (JsonSerializer.Deserialize<List<Notice>>(File.ReadAllText(path)) ?? [])
                        .Where(x => x is { Title: not null, Body: not null } && x.Utc >= DateTime.UtcNow.AddDays(-30))
                        .Take(30).ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
            return [];
        }
    }

    internal void Add(string title, string body)
    {
        lock (_gate)
        {
            try
            {
                var entries = Read();
                var item = new Notice(DateTime.UtcNow, title[..Math.Min(title.Length, 120)], body[..Math.Min(body.Length, 512)]);
                if (entries.FirstOrDefault() is { } last && last.Title == item.Title &&
                    last.Body == item.Body && item.Utc - last.Utc < TimeSpan.FromMinutes(1)) return;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(entries.Prepend(item).Take(30)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
