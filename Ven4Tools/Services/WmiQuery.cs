using System;
using System.Management;

namespace Ven4Tools.Services
{
    /// <summary>
    /// Срок для WMI-запросов диагностики. По умолчанию у <see cref="ManagementObjectSearcher"/>
    /// срока нет: поставщик хранилища (MSFT_PhysicalDisk) при подвисшем USB-диске или
    /// Storage Spaces, а также повреждённый WMI держали «Здоровье дисков», «Проверку
    /// системы», «Готовность к Windows 11» и список дисков бенчмарка в вечном ожидании.
    /// По истечении срока запрос бросает ManagementException(Timedout) — его ловит уже
    /// существующая обработка ошибок вызывающего кода.
    /// </summary>
    internal static class WmiQuery
    {
        internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

        internal static ManagementObjectSearcher WithTimeout(this ManagementObjectSearcher searcher)
        {
            searcher.Options.Timeout = Timeout;
            return searcher;
        }
    }
}
