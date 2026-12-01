using System.Threading;

namespace Ven4Tools.Services
{
    /// <summary>
    /// Счётчик изменений состава установленных программ. Ставят и удаляют из многих мест
    /// (каталог, карточка, пины, «История», «Установленные», автообновление), а строки
    /// каталога пересчитывал не каждый вход: в списке оставалось «Установлено» у уже
    /// удалённой программы. Раздел запоминает номер и пересчитывает, если он сменился.
    /// </summary>
    internal static class InstalledAppsChanges
    {
        private static int _version;

        public static int Version => Volatile.Read(ref _version);

        public static void Bump() => Interlocked.Increment(ref _version);
    }
}
