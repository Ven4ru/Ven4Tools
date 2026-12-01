namespace Ven4Tools.Services
{
    /// <summary>
    /// Уведомление об итоге одиночной установки — по той же настройке, что у пачки каталога.
    /// Окно карточки могли закрыть, не дождавшись, а пин итога не показывает вовсе.
    /// </summary>
    internal static class InstallNotice
    {
        public static void Show(string appName, bool success, string message)
        {
            if (!ProfileService.Current.NotifyInstallComplete) return;
            UpdateBackgroundService.ShowNotification(
                success ? "Установка завершена" : "Установка не удалась",
                $"{appName}: {message}");
        }
    }
}
