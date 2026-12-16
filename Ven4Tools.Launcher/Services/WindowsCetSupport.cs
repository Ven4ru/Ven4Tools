// Services/WindowsCetSupport.cs
using System;
using Microsoft.Win32;

namespace Ven4Tools.Launcher.Services
{
    /// <summary>
    /// Запустится ли на этой Windows программа .NET 10 с флагом CET_COMPAT.
    ///
    /// Среда .NET 10 при включённом теневом стеке требует QueueUserAPC2 со «специальным
    /// APC пользовательского режима» (dotnet/runtime, src/coreclr/vm/threads.cpp,
    /// Thread::StaticInitialize — «Your Windows doesn't fully support CET») и без неё
    /// завершается при старте. На Windows 10 20H1–22H2 (сборки 19041–19045) это есть
    /// только в обновлённых сборках: 19045.2965 — падает, 19045.6456 (KB5066791,
    /// октябрь 2025) — работает. Граница та же, что у установщика (CET_OK_UBR в
    /// installer\Ven4Tools.Setup.nsi).
    /// </summary>
    internal static class WindowsCetSupport
    {
        /// <summary>Наименьший проверенный UBR, на котором обычная сборка работает.</summary>
        public const int CetOkUbr = 6456;

        /// <summary>Чистая функция: сборка и UBR → нужна ли сборка без CET.</summary>
        internal static bool NeedsWorkaround(int build, int ubr) =>
            build >= 19041 && build <= 19045 && ubr < CetOkUbr;

        /// <summary>Номер сборки и UBR текущей Windows (0, если не прочитались).</summary>
        public static (int Build, int Ubr) ReadCurrent()
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                int build = int.TryParse(key?.GetValue("CurrentBuildNumber") as string, out int b) ? b : 0;
                int ubr = key?.GetValue("UBR") is int u ? u : 0;
                return (build, ubr);
            }
            catch
            {
                return (0, 0);
            }
        }

        /// <summary>Текущая Windows — без нужного обновления (читается каждый раз).</summary>
        public static bool CurrentNeedsWorkaround()
        {
            var (build, ubr) = ReadCurrent();
            return NeedsWorkaround(build, ubr);
        }
    }
}
