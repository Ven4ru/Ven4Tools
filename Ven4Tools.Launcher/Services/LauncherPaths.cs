using System;
using System.IO;

namespace Ven4Tools.Launcher.Services
{
    /// <summary>
    /// Общие пути и имена файлов лаунчера — единый источник вместо повторяющихся
    /// строковых литералов, разбросанных по коду.
    /// </summary>
    internal static class LauncherPaths
    {
        // Имя исполняемого файла клиента Ven4Tools.
        public const string ClientExeName = "Ven4Tools.exe";

        // Полный путь к файлу последнего краш-отчёта клиента:
        // %LocalAppData%\Ven4Tools\crash_last.json.
        public static string CrashReportPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Ven4Tools", "crash_last.json");

        // Имя папки клиента внутри папки установки.
        internal static string SafeInstallRoot(string root, string dataFolder)
        {
            if (!string.IsNullOrWhiteSpace(root) &&
                InstallPathGuard.IsClientPathSafe(Path.Combine(root, ClientFolderName), dataFolder))
                return root;
            return DefaultInstallRoot;
        }

        public const string ClientFolderName = "Ven4Tools_Client";

        /// <summary>
        /// Папка установки клиента по умолчанию для НОВЫХ установок:
        /// %LocalAppData%\Programs\Ven4Tools — то же место, куда ставят себя без UAC
        /// браузеры, редакторы и обновляльщики. Раньше по умолчанию были «Документы»,
        /// а они на свежей Windows 11 всё чаще лежат в OneDrive (синхронизация сотен
        /// мегабайт программы в облако, файлы-заглушки) и защищены «Контролируемым
        /// доступом к папкам» Defender, который молча запрещает запись неизвестным
        /// программам. Существующие установки это умолчание не трогает.
        /// </summary>
        public static string DefaultInstallRoot => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Ven4Tools");

        // Журнал незавершённого переноса клиента (см. ClientMoveJournal) — в данных
        // лаунчера, а не рядом с папками, которые перенос создаёт и удаляет.
        public static string ClientMoveJournalPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Ven4Tools", "Launcher", "client-move.json");

        // Резолвинга пути к папке клиента здесь намеренно нет. Он был добавлен как
        // «общий метод для MainWindow и CliInstallRunner», но по факту не вызывался
        // ниоткуда: CliInstallRunner переиспользует сам MainWindow целиком, а тот
        // считает путь у себя (MainWindow.xaml.cs / MainWindow.Download.cs). Второй
        // экземпляр той же логики, в который никто не заходит, опаснее его отсутствия —
        // правку пути сделали бы в нём и не увидели бы никакого эффекта.
    }
}
