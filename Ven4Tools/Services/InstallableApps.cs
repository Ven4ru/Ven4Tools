using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Ven4Tools.Models;

namespace Ven4Tools.Services
{
    /// <summary>
    /// Программа по Id так, как её видит список каталога: с альтернативным источником
    /// пользователя, добавленные вручную — тоже. Пины и «История» собирали её сами из
    /// каталога: теряли альтернативный источник и ставили то, что в списке «Недоступно».
    /// </summary>
    internal static class InstallableApps
    {
        public static AppInfo FromCatalog(Models.App catalogApp)
        {
            var app = new AppInfo
            {
                Id = catalogApp.Id,
                DisplayName = catalogApp.Name,
                // По категории SourceOrderService выбирает порядок источников.
                Category = AppCategoryHelper.Parse(catalogApp.Category),
                InstallerUrls = !string.IsNullOrEmpty(catalogApp.DownloadUrl)
                    ? new List<string> { catalogApp.DownloadUrl } : new List<string>(),
                AlternativeId = catalogApp.WingetId,
                IsUserAdded = false,
                ChocoId = catalogApp.ChocoId,
                // Без SHA256 прямая ссылка не выполняется.
                Sha256 = catalogApp.Sha256,
                RegionNote = catalogApp.RegionNote
            };
            if (!string.IsNullOrEmpty(catalogApp.SilentArgs)) app.SilentArgs = catalogApp.SilentArgs;
            return app;
        }

        /// <returns>null — программы нет ни в каталоге, ни среди добавленных.</returns>
        public static AppInfo? Find(string appId)
        {
            var manager = new AppManager();
            if (manager.GetAppById(appId) is { } userApp) return userApp;
            var catalogApp = CatalogLoaderService.State.Catalog?.Apps.FirstOrDefault(a => a.Id == appId);
            if (catalogApp == null) return null;
            manager.AddCatalogApp(FromCatalog(catalogApp));
            manager.LoadAlternativeSources();
            return manager.GetAppById(appId);
        }

        /// <summary>
        /// Причина, по которой список не дал бы поставить программу; null — ставить можно.
        /// Правило то же, что у строки каталога (<see cref="ViewModels.AppRowViewModel.IsInstallBlocked"/>).
        /// </summary>
        public static async Task<string?> BlockedReasonAsync(AppInfo app)
        {
            using var checker = new AvailabilityChecker();
            var (status, _) = await checker.CheckAppAvailabilityWithSize(app);
            var row = new ViewModels.AppRowViewModel(app)
            {
                Availability = status switch
                {
                    AvailabilityChecker.AvailabilityStatus.Available => ViewModels.AppRowViewModel.RowAvailability.Available,
                    AvailabilityChecker.AvailabilityStatus.Unavailable => ViewModels.AppRowViewModel.RowAvailability.Unavailable,
                    AvailabilityChecker.AvailabilityStatus.RegionBlocked => ViewModels.AppRowViewModel.RowAvailability.RegionBlocked,
                    _ => ViewModels.AppRowViewModel.RowAvailability.Unknown
                }
            };
            return row.IsInstallBlocked ? row.InstallBlockedReason : null;
        }
    }
}
