using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Ven4Tools.Models;
using Ven4Tools.Services;

namespace Ven4Tools.ViewModels
{
    // Обёртка над AppRowViewModel для карточки приложения (прототип,
    // 2026-07-17). Не дублирует состояние строки каталога — читает его
    // напрямую и вызывает существующие/новые сервисы установки.
    public sealed class AppCardViewModel : INotifyPropertyChanged
    {
        public AppRowViewModel Row { get; }
        private readonly Func<string, Task<bool>> _confirmPmInstall;
        private readonly string _installDrive;

        public event Action? RequestClose;

        public AppCardViewModel(AppRowViewModel row, Func<string, Task<bool>> confirmPmInstall, string installDrive)
        {
            Row = row;
            _confirmPmInstall = confirmPmInstall;
            _installDrive = installDrive;
            // Карточка не дублирует состояние строки, а читает его напрямую (CanLaunch,
            // IsInstalled и т.д. — проброшенные геттеры), но WPF-биндинг обновляет
            // значение только когда САМА AppCardViewModel поднимает PropertyChanged для
            // своего свойства. Без этой подписки фоновый пересчёт строки
            // (CatalogViewModel.UpdateInstalledStatusAsync — переиндексация Play-кнопки
            // при каждом обновлении статуса установленных) не долетал бы до уже открытой
            // карточки: она замирала на значении, актуальном в момент открытия. Снимается
            // в Detach() при закрытии окна (AppCardWindow.Closed), чтобы Row не держал
            // ссылку на закрытую карточку.
            Row.PropertyChanged += Row_PropertyChanged;

            LaunchCommand = new RelayCommand(_ =>
            {
                Row.LaunchCommand.Execute(null);
                // Row.Launch() сбрасывает LaunchPath в null при неудаче (см.
                // AppRowViewModel.Launch) — на этом различаем успех/провал без
                // отдельного возвращаемого значения у команды.
                if (Row.LaunchPath != null)
                {
                    RequestClose?.Invoke();
                }
                else
                {
                    StatusText = "❌ Не удалось запустить приложение";
                    OnPropertyChanged(nameof(CanLaunch));
                    OnPropertyChanged(nameof(ShowLaunchButton));
                }
            }, _ => Row.CanLaunch && !IsBusy);

            InstallCommand   = RelayCommand.FromAsync(async _ => await InstallAsync(),   _ => !IsInstalled && !Row.JustInstalled && !IsBusy && !Row.IsInstallBlocked);
            // Переустановка сначала удаляет: без доступного источника программа осталась бы удалённой.
            ReinstallCommand = RelayCommand.FromAsync(async _ => await ReinstallAsync(), _ => IsInstalled && !IsBusy && !Row.IsInstallBlocked && !NoOfflineSource);
            // Удаление из карточки шло сразу по нажатию, без вопроса, — в отличие от той же
            // кнопки на «Установленных». Подтверждение — тем же текстом, что там.
            UninstallCommand = RelayCommand.FromAsync(async _ =>
            {
                if (MessageBox.Show($"Удалить «{Row.DisplayName}»?", "Подтверждение",
                        System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question) != System.Windows.MessageBoxResult.Yes) return;
                await UninstallAsync();
            }, _ => IsInstalled && !IsBusy);

            TogglePinCommand = new RelayCommand(_ =>
            {
                if (IsPinned) PinnedAppsService.Unpin(Row.AppId);
                else if (!PinnedAppsService.IsFull) PinnedAppsService.Pin(Row.AppId);
                else return; // лимит достигнут — PinTooltip уже объясняет почему кнопка не действует
                OnPropertyChanged(nameof(IsPinned));
                OnPropertyChanged(nameof(PinGlyph));
                OnPropertyChanged(nameof(PinTooltip));
            });
        }

        public string DisplayName => Row.DisplayName;
        public string CategoryString => Row.CategoryString;
        public BitmapImage? Icon => Row.Icon;

        public string Description => string.IsNullOrWhiteSpace(Row.Description)
            ? "Описание отсутствует."
            : Row.Description!;

        public string? OfficialSiteUrl => HomepageUrlHelper.ExtractHomepage(Row.App.InstallerUrls.FirstOrDefault());

        public string VersionText => IsInstalled && !string.IsNullOrEmpty(Row.InstalledVersion)
            ? Row.InstalledVersion!
            : (Row.CatalogVersion is { Length: > 0 } v ? v : "—");

        public string SizeText => Row.CatalogSizeText is { Length: > 0 } s ? s : "—";

        public string PackageIdText => Row.App.AlternativeId is { Length: > 0 } wid
            ? wid
            : (Row.App.ChocoId is { Length: > 0 } cid ? cid : "—");

        public bool IsInstalled => Row.IsInstalled;
        public bool CanLaunch => Row.CanLaunch;

        public bool IsPinned => PinnedAppsService.IsPinned(Row.AppId);
        public string PinGlyph => IsPinned ? "📌" : "📍";
        public string PinTooltip => IsPinned
            ? "Открепить от панели быстрого доступа."
            : PinnedAppsService.IsFull
                ? $"Панель быстрого доступа заполнена (максимум {PinnedAppsService.MaxPins})."
                : "Закрепить на панели быстрого доступа над каталогом.";

        // Видимость кнопок карточки. Вынесено в вычисляемые свойства, чтобы во
        // время «Переустановить» (Uninstall→Install) набор кнопок не мигал:
        // фаза удаления кратковременно делает IsInstalled=false, что иначе
        // показало бы кнопку «Установить» между фазами. Пока IsReinstalling=true
        // все кнопки действий скрыты — виден только StatusText.
        public bool ShowLaunchButton => Row.CanLaunch && !IsReinstalling;
        public bool ShowInstallButton => !IsInstalled && !IsReinstalling;
        public bool ShowInstalledActions => IsInstalled && !IsReinstalling;

        // Та же причина, что блокирует строку в списке; пусто — надпись скрыта.
        public string InstallBlockedReason =>
            Row.InstallBlockedReason is { Length: > 0 } reason ? reason
            : Row.JustInstalled && !IsInstalled ? "Только что установлено. Обновите каталог, чтобы программа определилась."
            : NoOfflineSource ? "Офлайн-режим: установщика нет в кэше, переустановить нечем."
            : "";

        // В офлайне доступность строки «неизвестна» и не блокирует, а установка откажет уже
        // ПОСЛЕ удаления: переустановка оставила бы человека без программы.
        private bool NoOfflineSource =>
            OfflineService.IsOffline &&
            !(HashHelper.HasExpectedHash(Row.App.Sha256) && OfflineService.HasCachedInstaller(Row.AppId)) &&
            !(!string.IsNullOrEmpty(Row.App.LocalInstallerPath) && System.IO.File.Exists(Row.App.LocalInstallerPath));

        /// <summary>Из карточки что-то поставили или удалили — каталогу пора пересчитать строки.</summary>
        public bool Changed { get; private set; }

        private bool _isBusy;
        public bool IsBusy
        {
            get => _isBusy;
            private set { _isBusy = value; OnPropertyChanged(); RefreshCommands(); }
        }

        private bool _isReinstalling;
        public bool IsReinstalling
        {
            get => _isReinstalling;
            private set
            {
                _isReinstalling = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ShowLaunchButton));
                OnPropertyChanged(nameof(ShowInstallButton));
                OnPropertyChanged(nameof(ShowInstalledActions));
            }
        }

        private string _statusText = "";
        public string StatusText
        {
            get => _statusText;
            private set { _statusText = value; OnPropertyChanged(); }
        }

        public RelayCommand LaunchCommand { get; }
        public RelayCommand InstallCommand { get; }
        public RelayCommand ReinstallCommand { get; }
        public RelayCommand UninstallCommand { get; }
        public RelayCommand TogglePinCommand { get; }

        private void RefreshCommands()
        {
            LaunchCommand.RaiseCanExecuteChanged();
            InstallCommand.RaiseCanExecuteChanged();
            ReinstallCommand.RaiseCanExecuteChanged();
            UninstallCommand.RaiseCanExecuteChanged();
        }

        private void RaiseInstallStateChanged()
        {
            OnPropertyChanged(nameof(IsInstalled));
            OnPropertyChanged(nameof(CanLaunch));
            OnPropertyChanged(nameof(VersionText));
            OnPropertyChanged(nameof(ShowLaunchButton));
            OnPropertyChanged(nameof(ShowInstallButton));
            OnPropertyChanged(nameof(ShowInstalledActions));
            OnPropertyChanged(nameof(InstallBlockedReason));
            RefreshCommands();
        }

        private Task InstallAsync() => RunExclusiveAsync(InstallCoreAsync);

        private Task UninstallAsync() => RunExclusiveAsync(async () => { await UninstallCoreAsync(); });

        // Удаление и установка — под одним захватом семафора: раньше между ними мог
        // вклиниться другой установщик, и программа оставалась удалённой.
        private async Task ReinstallAsync()
        {
            IsReinstalling = true;
            try
            {
                await RunExclusiveAsync(async () =>
                {
                    if (await UninstallCoreAsync()) await InstallCoreAsync();
                });
            }
            finally
            {
                IsReinstalling = false;
                RaiseInstallStateChanged();
            }
        }

        private async Task RunExclusiveAsync(Func<Task> action)
        {
            // Тот же гейт занятости общего семафора, что перед установкой из каталога/
            // истории/пина: без него карточка молча ждала бы чужую установку.
            if (Views.UiGuards.WarnIfInstallBusy()) return;

            IsBusy = true;
            try
            {
                await InstallationService.InstallSemaphore.WaitAsync();
                try { await action(); }
                finally { InstallationService.InstallSemaphore.Release(); }
            }
            catch (Exception ex)
            {
                // Ловит и исключения до захвата семафора: иначе IsBusy остался бы true,
                // а кнопки карточки — залипшими.
                StatusText = $"❌ {ex.Message}";
                AppLogger.Write(ex, "AppCardViewModel");
            }
            finally
            {
                IsBusy = false;
                RaiseInstallStateChanged();
            }
        }

        private async Task InstallCoreAsync()
        {
            StatusText = "Установка...";
            using var installService = new InstallationService();
            var progress = new Progress<AppInstallProgress>(p => StatusText = p.Status);
            var result = await installService.InstallAppAsync(
                Row.App, new[] { "winget", "msstore" }, CancellationToken.None, progress,
                _installDrive, Row.PinnedVersion, _confirmPmInstall);
            if (result.Success)
            {
                Changed = true;
                Row.IsInstalled = true;
                // Не «✅ Установлено» поверх всего: сюда входят и «нужна перезагрузка», и
                // «не удалось подтвердить» — показываем то же, что список.
                StatusText = result.Progress.Status;
            }
            else
            {
                StatusText = $"❌ {result.Message}";
            }
            // Карточку могли закрыть, не дождавшись: итог должен остаться в журнале.
            AppLogger.Write(result.Success
                ? $"✅ {Row.DisplayName}: {result.Message}"
                : $"❌ {Row.DisplayName}: {result.Message}");
        }

        private async Task<bool> UninstallCoreAsync()
        {
            StatusText = "Удаление...";
            string name = await InstalledAppsService.FindRegistryNameAsync(Row.App.AlternativeId) ?? Row.DisplayName;
            var result = await AppUninstallService.UninstallAsync(Row.App.AlternativeId, name);
            if (!result.Ok)
            {
                StatusText = "⚠ Не удалено";
                AppLogger.Write($"⚠ {Row.DisplayName}: не удалено — {result.Reason}");
                return false;
            }
            Changed = true;
            Row.IsInstalled = false;
            Row.JustInstalled = false;
            Row.LaunchPath = null;
            StatusText = "✅ Удалено";
            return true;
        }

        // Изменения строки, актуальные для карточки, и какие собственные свойства
        // карточки по ним нужно перепроверить — та же связка, что RaiseInstallStateChanged
        // поднимает вручную после Install/Uninstall/Reinstall, только теперь ещё и на
        // события, пришедшие СНАРУЖИ (фоновое обновление статуса каталога).
        private void Row_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(AppRowViewModel.IsInstalled):
                case nameof(AppRowViewModel.InstalledVersion):
                case nameof(AppRowViewModel.HasUpdate):
                    OnPropertyChanged(nameof(IsInstalled));
                    OnPropertyChanged(nameof(VersionText));
                    OnPropertyChanged(nameof(ShowInstallButton));
                    OnPropertyChanged(nameof(ShowInstalledActions));
                    RefreshCommands();
                    break;
                case nameof(AppRowViewModel.Availability):
                case nameof(AppRowViewModel.JustInstalled):
                    OnPropertyChanged(nameof(InstallBlockedReason));
                    RefreshCommands();
                    break;
                case nameof(AppRowViewModel.CanLaunch):
                    OnPropertyChanged(nameof(CanLaunch));
                    OnPropertyChanged(nameof(ShowLaunchButton));
                    RefreshCommands();
                    break;
            }
        }

        // Вызывается при закрытии окна карточки (AppCardWindow.Closed) — без отписки
        // Row держал бы ссылку на закрытую карточку до конца жизни строки каталога.
        public void Detach() => Row.PropertyChanged -= Row_PropertyChanged;

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
