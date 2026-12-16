using System;
using System.IO;

namespace Ven4Tools.Shared;

internal static class SharedAppearance
{
    private static readonly string FileName = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ven4Tools", "appearance-v1.txt");

    internal static bool Valid(string? theme) => theme is "dark" or "light" or "teal" or "web";

    public static (string? Theme, bool Linked) Read()
    {
        try
        {
            if (File.Exists(FileName) && new FileInfo(FileName).Length <= 64)
            {
                var parts = File.ReadAllText(FileName).Split('|');
                if (parts.Length == 2 && Valid(parts[0])) return (parts[0], parts[1] == "1");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return (null, false);
    }

    public static bool Save(string theme, bool link)
    {
        if (!Valid(theme)) return false;
        string tmp = FileName + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);
            File.WriteAllText(tmp, theme + (link ? "|1" : "|0"));
            File.Move(tmp, FileName, true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        finally
        {
            try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
