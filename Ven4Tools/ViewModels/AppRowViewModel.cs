using System;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Ven4Tools.Helpers;
using Ven4Tools.Models;
using Ven4Tools.Services;

namespace Ven4Tools.ViewModels
{
    // Модель строки каталога. До перехода на MVVM (2026-07-13) code-behind вкладки
    // строил StackPanel на каждое приложение императивно в коде — здесь то же самое
    // поведение выражено как биндящиеся свойства, а CatalogTab.xaml (DataTemplate)
    // сам решает, как их отрисовать. Это разделение позволяет добавлять новые
    // действия (см. LaunchCommand ниже) без хирургии над кодом построения UI —
    // проверено прототипом в scratch-проекте перед переносом сюда.
    public sealed class AppRowViewModel : ViewModelBase
    {
        public AppInfo App { get; }
        public string AppId => App.Id;
        public int PopularRank => PopularApps.Rank(AppId);
        public string DisplayName => App.DisplayName;
        public string CategoryString => App.CategoryString;
        public bool IsUserAdded => App.IsUserAdded;

        // Порядок вывода категорий должен быть фиксированным (как раньше — Expander'ы
        // в CatalogTab.xaml.cs шли в этом же порядке объявления), а не алфавитным.
        // Номер в AppCategory с порядком вывода больше не совпадает: новые категории
        // дописываются в конец перечисления, поэтому ранг берётся из AppCategoryHelper.
        public int CategorySortOrder => AppCategoryHelper.SortOrder(App.Category);

        // AutomationId для FlaUI-тестов (chkApp_{id}) — раньше выставлялся
        // AutomationProperties.SetAutomationId в коде, здесь тот же формат через
        // биндинг с StringFormat в CatalogTab.xaml.
        public string CheckBoxAutomationId => $"chkApp_{AppId}";

        public string? IconUrl { get; set; }

        // Описание/версия/размер из каталога (master.json) — раньше эти поля
        // JSON молча игнорировались (AppInfo их не содержит), для карточки
        // приложения нужны отдельно от IconUrl тем же способом.
        public string? Description { get; set; }

        // Идентификаторы источников установки, по которым тоже осмысленно искать.
        // В каталоге winget-идентификатор попадает в AppInfo.AlternativeId (так его
        // заполняет CatalogViewModel.SyncCatalogToAppManager из App.WingetId) —
        // отдельного поля WingetId у AppInfo нет. Свойства-обёртки нужны, чтобы
        // поиск не зависел от этой детали хранения.
        public string? WingetId => App.AlternativeId;
        public string? ChocoId => App.ChocoId;
        public string? RegionNote => App.RegionNote;

        /// <summary>
        /// Совпадает ли строка каталога с поисковым запросом. Раньше сравнивалось только
        /// отображаемое имя, из-за чего запросы вроде «архиватор» или «блокнот» ничего не
        /// находили в курируемом каталоге, хотя эти слова есть в описании приложения, —
        /// и каталог проигрывал внешнему поиску winget/Chocolatey. Теперь запрос ищется
        /// без учёта регистра ещё и в описании, и в идентификаторах winget/Chocolatey
        /// (по ним ищут, когда знают точное имя пакета).
        /// </summary>
        public bool MatchesSearch(string? searchText)
        {
            if (string.IsNullOrWhiteSpace(searchText)) return true;

            string query = searchText.Trim();
            return ContainsQuery(DisplayName, query)
                || ContainsQuery(Description, query)
                || ContainsQuery(WingetId, query)
                || ContainsQuery(ChocoId, query);
        }

        private static bool ContainsQuery(string? value, string query) =>
            !string.IsNullOrEmpty(value) && value.Contains(query, StringComparison.OrdinalIgnoreCase);

        // Версия из каталога (последняя доступная) — отличается от InstalledVersion
        // (реально установленной), нужна для карточки, когда приложение ещё не
        // установлено.
        public string? CatalogVersion { get; set; }

        public string? CatalogSizeText { get; set; }

        // Из каталога (Models.App.Profile) — "basic"/"extended"/"full", для фильтра
        // ApplyProfileFilters. У пользовательских приложений всегда "full" (видимы
        // в любом режиме — так же вело себя вычисление profileOk=true при appId==null
        // в прежнем code-behind вкладки, до перехода на MVVM).
        public string Profile { get; set; } = "full";

        private bool _matchesProfile = true;
        public bool MatchesProfile
        {
            get => _matchesProfile;
            set => SetField(ref _matchesProfile, value);
        }

        public AppRowViewModel(AppInfo app)
        {
            App = app;
        }

        private BitmapImage? _icon;
        public BitmapImage? Icon
        {
            get => _icon;
            private set => SetField(ref _icon, value);
        }

        public async System.Threading.Tasks.Task LoadIconAsync()
        {
            if (string.IsNullOrWhiteSpace(IconUrl)) return;
            var bitmap = await IconCache.GetIconAsync(IconUrl);
            if (bitmap != null) Icon = bitmap;
        }

        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (!SetField(ref _isSelected, value)) return;
                OnPropertyChanged(nameof(SelectLabel));
                SelectionChanged?.Invoke();
            }
        }

        public event Action? SelectionChanged;

        // ── Карточка каталога ───────────────────────────────────────────────────

        /// <summary>Версия и размер одной строкой под названием: «157.0 · 89,6 МБ».</summary>
        public string CardMetaText
        {
            get
            {
                string size = CatalogSize.ToDisplay(CatalogSizeText);
                bool hasVersion = !string.IsNullOrWhiteSpace(CatalogVersion);
                if (hasVersion && size.Length > 0) return $"{CatalogVersion} · {size}";
                if (hasVersion) return CatalogVersion!;
                if (size.Length > 0) return size;
                return IsUserAdded ? "добавлено вручную" : "";
            }
        }

        /// <summary>Первая буква или цифра названия — стоит на месте значка, пока его нет.</summary>
        public string Monogram
        {
            get
            {
                foreach (char c in DisplayName ?? "")
                    if (char.IsLetterOrDigit(c)) return char.ToUpperInvariant(c).ToString();
                return "•";
            }
        }

        /// <summary>Размер для строки в панели «Ваш набор»; прочерк, если он неизвестен.</summary>
        public string SetSizeText => CatalogSize.ToDisplay(CatalogSizeText) is { Length: > 0 } size ? size : "—";

        /// <summary>
        /// Подпись переключателя «в набор» на карточке. Причина недоступности названа
        /// словами: серая кнопка без объяснения выглядит как сбой.
        /// </summary>
        public string SelectLabel =>
            IsSelected ? "✓ В наборе"
            : JustInstalled ? "Установлено"
            : !IsSelectable ? "Недоступно"
            : "Добавить";

        private bool _isFavorite;
        public bool IsFavorite
        {
            get => _isFavorite;
            set
            {
                if (SetField(ref _isFavorite, value))
                {
                    OnPropertyChanged(nameof(FavoriteGlyph));
                    OnPropertyChanged(nameof(FavoriteTooltip));
                }
            }
        }

        public string FavoriteGlyph => IsFavorite ? "★" : "☆";
        // ClientUITests (Phase1DynamicButtonsTests.ЗвездаИзбранного_ПереключаетСостояние)
        // проверяет, что ToolTip реально меняется после клика — статичная строка
        // (как было в первой версии рефакторинга) ломала тест молча.
        public string FavoriteTooltip => IsFavorite ? "Убрать из избранного" : "Добавить в избранное";

        public enum RowAvailability { Checking, Available, Unavailable, Unknown, RegionBlocked }

        private RowAvailability _availability = RowAvailability.Checking;
        public RowAvailability Availability
        {
            get => _availability;
            set
            {
                if (SetField(ref _availability, value))
                {
                    OnPropertyChanged(nameof(RowBrush));
                    OnPropertyChanged(nameof(IsSelectable));
                    OnPropertyChanged(nameof(IsInstallBlocked));
                    OnPropertyChanged(nameof(InstallBlockedReason));
                    OnPropertyChanged(nameof(SelectLabel));
                    OnPropertyChanged(nameof(ShowSuggestButton));
                    OnPropertyChanged(nameof(StatusTooltip));
                    OnPropertyChanged(nameof(ShowRegionBlockedGlyph));
                    OnPropertyChanged(nameof(RegionBlockedTooltip));
                }
            }
        }

        // JustInstalled блокирует чекбокс так же, как оригинал (IsEnabled=false после
        // успешной установки в рамках текущей сессии) — раньше строка лишь тускнела
        // (RowBrush), но оставалась выбираемой.
        // RegionBlocked — тоже реальный замер "сейчас не получится": попытка
        // установить прямо сейчас (без VPN) провалилась бы так же, как Unavailable.
        // Разблокируется само при следующей проверке, если результат изменится
        // (например, пользователь включил VPN) — см. CatalogViewModel.Availability.
        public bool IsSelectable => !IsInstallBlocked && !JustInstalled;

        // Единое правило «поставить сейчас не получится» для списка и окна карточки.
        // Checking и Unknown не блокируют: это не отказ, а его отсутствие.
        public bool IsInstallBlocked =>
            Availability is RowAvailability.Unavailable or RowAvailability.RegionBlocked;

        /// <summary>Почему установка недоступна — словами; пусто, если доступна.</summary>
        public string InstallBlockedReason => Availability switch
        {
            RowAvailability.Unavailable => "Сейчас недоступно: ни один источник не отдаёт установщик.",
            RowAvailability.RegionBlocked => RegionBlockedTooltip,
            _ => ""
        };

        public bool ShowSuggestButton =>
            (Availability == RowAvailability.Unavailable || Availability == RowAvailability.RegionBlocked)
            && !IsUserAdded;

        // Региональная блокировка показывается ОТДЕЛЬНЫМ значком 🌍 рядом с названием,
        // а не перекраской названия: отдельный значок 🌍 — не тот же, что у обычной
        // недоступности. Тот же приём, что у 🔒 (ShowLaunchBlocked)
        // в CatalogTab.xaml: видимость через BoolToVis, свой тултип.
        public bool ShowRegionBlockedGlyph => Availability == RowAvailability.RegionBlocked;

        // Текст у значка — без 🌍-префикса: эмодзи уже нарисовано самим значком.
        // Сноска каталога (regionNote) — только объяснение результата замера, никогда
        // не вердикт: нет сноски — общая формулировка, есть — её текст.
        public string RegionBlockedTooltip =>
            string.IsNullOrWhiteSpace(RegionNote)
                ? "Похоже, издатель не отдаёт эту программу в вашем регионе"
                : RegionNote;

        // Скрыть можно только каталожные приложения — у пользовательских уже есть
        // свой способ убрать из списка (кнопка ❌, RemoveUserAppCommand), и это
        // необратимо, в отличие от скрытия.
        public bool ShowHideButton => !IsUserAdded;

        private bool _isInstalled;
        public bool IsInstalled
        {
            get => _isInstalled;
            set
            {
                if (SetField(ref _isInstalled, value))
                {
                    OnPropertyChanged(nameof(RowBrush));
                    OnPropertyChanged(nameof(StatusTooltip));
                    // Оба вычисляются и из IsInstalled: удаление из карточки сбрасывает
                    // IsInstalled, а LaunchBlockedReason остаётся прежним — без этих
                    // уведомлений значок 🔒 висел на уже удалённом приложении.
                    OnPropertyChanged(nameof(CanLaunch));
                    OnPropertyChanged(nameof(ShowLaunchBlocked));
                }
            }
        }

        private string? _installedVersion;
        public string? InstalledVersion
        {
            get => _installedVersion;
            set { if (SetField(ref _installedVersion, value)) OnPropertyChanged(nameof(StatusTooltip)); }
        }

        private bool _hasUpdate;
        public bool HasUpdate
        {
            get => _hasUpdate;
            set
            {
                if (SetField(ref _hasUpdate, value))
                {
                    OnPropertyChanged(nameof(RowBrush));
                    OnPropertyChanged(nameof(StatusTooltip));
                }
            }
        }

        // Пользователь решил пропустить конкретное обновление (см.
        // Services/IgnoredUpdatesService.cs). Не путать с PinnedVersion ниже —
        // то выбор версии для установки прямо сейчас, а это «не напоминать
        // про эту версию». Строка при этом не красится оранжевым и получает
        // отдельный тултип, но сама возможность установить обновление остаётся.
        private bool _isUpdateIgnored;
        public bool IsUpdateIgnored
        {
            get => _isUpdateIgnored;
            set
            {
                if (SetField(ref _isUpdateIgnored, value))
                {
                    OnPropertyChanged(nameof(RowBrush));
                    OnPropertyChanged(nameof(StatusTooltip));
                    OnPropertyChanged(nameof(IgnoreUpdateGlyph));
                    OnPropertyChanged(nameof(IgnoreUpdateTooltip));
                }
            }
        }

        public string IgnoreUpdateGlyph => IsUpdateIgnored ? "🔔" : "🔕";
        public string IgnoreUpdateTooltip => IsUpdateIgnored
            ? "Показывать это обновление снова"
            : "Пропустить это обновление (до выхода следующей версии)";

        private bool _justInstalled;
        // Приложение установлено в рамках текущей сессии (только что) — тускнеет
        // и блокируется, как в реальном клиенте после успешной установки.
        public bool JustInstalled
        {
            get => _justInstalled;
            set
            {
                if (SetField(ref _justInstalled, value))
                {
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(RowBrush));
                    OnPropertyChanged(nameof(IsSelectable));
                    OnPropertyChanged(nameof(SelectLabel));
                }
            }
        }

        // Резервные кисти на случай, если словарь ресурсов недоступен (юнит-тесты,
        // дизайнер): те же цвета, что были зашиты в строке до перехода на темы.
        private static readonly Brush _fallbackMuted = CreateFrozen(Color.FromRgb(136, 136, 136));
        private static readonly Brush _fallbackUpdate = CreateFrozen(Color.FromRgb(255, 165, 0));
        private static readonly Brush _fallbackInstalled = CreateFrozen(Color.FromRgb(100, 149, 237));

        private static Brush CreateFrozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        // Тот же набор цветов, что был в code-behind вкладки до перехода на MVVM, —
        // сведено в одно вычисляемое свойство вместо императивной установки Foreground
        // в десятке разных мест.
        //
        // Цвета берутся из темы, а не из зашитых констант: пастельные LightGreen/
        // LightCoral на белой карточке «Светлой» темы давали контраст около 1.5:1 —
        // строка каталога буквально не читалась. Аллокации это не добавляет: кисти
        // тем заморожены в ThemeService и возвращаются по ссылке, а свойство
        // перечитывается биндингом для сотен строк при массовой проверке.
        public Brush RowBrush
        {
            get
            {
                if (JustInstalled) return BrushResolver.Resolve("TextSecondary", _fallbackMuted);
                if (IsInstalled)
                    return (HasUpdate && !IsUpdateIgnored)
                        ? BrushResolver.Resolve("StatusWarning", _fallbackUpdate)
                        : BrushResolver.Resolve("StatusInfo", _fallbackInstalled);
                return Availability switch
                {
                    RowAvailability.Available     => BrushResolver.Resolve("StatusSuccess", Brushes.LightGreen),
                    RowAvailability.Unavailable   => BrushResolver.Resolve("StatusDanger", Brushes.LightCoral),
                    // RegionBlocked намеренно НЕ перекрашивает название:
                    // это ОТДЕЛЬНЫЙ значок 🌍 рядом с именем, а не ещё один цвет строки —
                    // см. ShowRegionBlockedGlyph и CatalogTab.xaml. Уходит в ветку по
                    // умолчанию (обычный приглушённый цвет), как Unknown/Checking.
                    _                             => BrushResolver.Resolve("TextSecondary", Brushes.Gray)
                };
            }
        }

        /// <summary>
        /// Перечитать цвета строки после смены темы.
        /// <para>
        /// <see cref="RowBrush"/> — не биндинг на <c>DynamicResource</c>, а разовый
        /// снимок ресурса в момент вызова геттера, и до этого метода геттер
        /// перевызывался ТОЛЬКО при смене статуса строки (сеттеры
        /// <see cref="Availability"/>/<see cref="IsInstalled"/>/<see cref="HasUpdate"/>/
        /// <see cref="IsUpdateIgnored"/>/<see cref="JustInstalled"/> выше). Из-за этого
        /// после переключения темы на ходу все строки каталога оставались в цветах
        /// прежней темы — в «Светлой» это давало пастельные #4ADE80/#F87171 на белой
        /// карточке, контраст около 1.7-2.1:1 вместо 4.5:1, ровно тот дефект, ради
        /// которого у «Светлой» вообще свои цвета статусов.
        /// </para>
        /// <para>
        /// Строка подписывается на <c>ThemeService.ThemeChanged</c> не сама:
        /// строк семьдесят с лишним, и они пересоздаются при каждой перестройке
        /// каталога — подписка каждой на статическое событие удерживала бы их все
        /// от сборки мусора. Обходит коллекцию единственный долгоживущий владелец,
        /// <c>CatalogViewModel</c>.
        /// </para>
        /// </summary>
        public void RefreshThemeBrushes() => OnPropertyChanged(nameof(RowBrush));

        public string StatusTooltip
        {
            get
            {
                if (IsInstalled)
                {
                    if (HasUpdate && IsUpdateIgnored) return $"✓ Установлено ({InstalledVersion}) | 🔕 Обновление пропущено";
                    if (HasUpdate) return $"✓ Установлено ({InstalledVersion}) | 🆙 Доступна новая версия";
                    return string.IsNullOrEmpty(InstalledVersion) ? "✓ Уже установлено" : $"✓ Установлено ({InstalledVersion})";
                }
                return Availability switch
                {
                    RowAvailability.Available     => $"✅ Доступно для установки ({(AvailableSizeMB > 0 ? $"~{AvailableSizeMB} МБ" : "размер неизвестен")})",
                    RowAvailability.Unavailable   => "❌ Недоступно",
                    // Текст один и тот же, что у значка 🌍 (RegionBlockedTooltip) — здесь он
                    // лишь получает эмодзи-префикс, как у соседних веток. Саму формулировку
                    // не дублируем: единственное место, где она живёт, — RegionBlockedTooltip.
                    RowAvailability.RegionBlocked => $"🌍 {RegionBlockedTooltip}",
                    // Во время ретрая проверки (только пользовательские приложения) показываем
                    // номер попытки — так же, как оригинальный CheckSingleAppAvailability.
                    // При обычной первой проверке RetryAttempt == 0 → статичный текст.
                    RowAvailability.Checking      => RetryAttempt > 0 ? $"⏳ Повторная проверка... ({RetryAttempt}/3)" : "⏳ Проверка доступности...",
                    _                             => "⚠️ Статус неизвестен"
                };
            }
        }

        // Размер загрузки (МБ) доступного приложения — заполняется проверкой
        // доступности (CheckAppAvailabilityWithSize) и подставляется в StatusTooltip,
        // как раньше делал code-behind вкладки. 0 → «размер неизвестен».
        private long _availableSizeMB;
        public long AvailableSizeMB
        {
            get => _availableSizeMB;
            set { if (SetField(ref _availableSizeMB, value)) OnPropertyChanged(nameof(StatusTooltip)); }
        }

        // Номер текущей попытки повторной проверки доступности (1..2) — только для
        // пользовательских приложений в ретрай-цикле CatalogViewModel. 0 — обычная
        // первая проверка (без счётчика в тултипе).
        private int _retryAttempt;
        public int RetryAttempt
        {
            get => _retryAttempt;
            set { if (SetField(ref _retryAttempt, value)) OnPropertyChanged(nameof(StatusTooltip)); }
        }

        // ── Версии (пин конкретной версии вместо "Последняя") ──────────────────

        public ObservableCollection<string> VersionOptions { get; } = new() { "Последняя" };

        private string _selectedVersionOption = "Последняя";
        public string SelectedVersionOption
        {
            get => _selectedVersionOption;
            set => SetField(ref _selectedVersionOption, value);
        }

        public string? PinnedVersion => SelectedVersionOption == "Последняя" ? null : SelectedVersionOption;

        /// <summary>Самая новая версия из списка winget; null, пока список не загружен.</summary>
        public string? LatestVersion { get; private set; }

        /// <summary>Версия, до которой программу можно обновить; null — обновления нет.</summary>
        public string? UpdateVersion { get; set; }

        /// <summary>
        /// Подставляет список версий, сохраняя выбранную. false — выбранной в списке нет,
        /// строка вернулась к «Последней».
        /// </summary>
        public bool SetVersions(System.Collections.Generic.IReadOnlyList<string> versions)
        {
            string? pinned = PinnedVersion;
            bool kept = pinned == null || System.Linq.Enumerable.Contains(versions, pinned);
            VersionOptions.Clear();
            VersionOptions.Add("Последняя");
            foreach (var v in versions) VersionOptions.Add(v);
            LatestVersion = versions.Count > 0 ? versions[0] : null;
            SelectedVersionOption = kept && pinned != null ? pinned : "Последняя";
            IsVersionComboEnabled = true;
            return kept;
        }

        /// <summary>Возвращает выбранную раньше версию, не дожидаясь списка winget.</summary>
        public void RestoreVersion(string version)
        {
            if (!VersionOptions.Contains(version)) VersionOptions.Add(version);
            SelectedVersionOption = version;
            IsVersionComboEnabled = true;
        }

        /// <summary>Сменился пакет: версии прежнего пакета к нему не относятся.</summary>
        public void ResetVersions()
        {
            VersionOptions.Clear();
            VersionOptions.Add("Последняя");
            LatestVersion = null;
            SelectedVersionOption = "Последняя";
            IsVersionComboEnabled = false;
            OnPropertyChanged(nameof(ShowVersionCombo));
        }

        private bool _isVersionComboEnabled;
        public bool IsVersionComboEnabled
        {
            get => _isVersionComboEnabled;
            set => SetField(ref _isVersionComboEnabled, value);
        }

        public bool ShowVersionCombo => !string.IsNullOrEmpty(App.AlternativeId);

        // ── Play — резолвится только для HKLM/системных источников, см.
        // Services/AppLaunchResolver.cs. Единственная причина всего рефакторинга. ──

        private string? _launchPath;
        public string? LaunchPath
        {
            get => _launchPath;
            set
            {
                if (SetField(ref _launchPath, value))
                {
                    OnPropertyChanged(nameof(CanLaunch));
                    OnPropertyChanged(nameof(ShowLaunchBlocked));
                }
            }
        }

        public bool CanLaunch => IsInstalled && !string.IsNullOrEmpty(LaunchPath);

        private string? _launchBlockedReason;
        /// <summary>
        /// Почему у установленного приложения нет кнопки «Запустить». Заполняется, только
        /// когда exe найден, но его каталог отклонён проверкой прав (AppLaunchResolver);
        /// когда exe не нашёлся вовсе — null, объяснять нечего.
        /// </summary>
        public string? LaunchBlockedReason
        {
            get => _launchBlockedReason;
            set { if (SetField(ref _launchBlockedReason, value)) OnPropertyChanged(nameof(ShowLaunchBlocked)); }
        }

        /// <summary>Показывать значок с пояснением вместо кнопки запуска.</summary>
        public bool ShowLaunchBlocked => IsInstalled && !CanLaunch && !string.IsNullOrEmpty(LaunchBlockedReason);

        public RelayCommand LaunchCommand => _launchCommand ??= new RelayCommand(_ => Launch());
        private RelayCommand? _launchCommand;

        private void Launch()
        {
            if (string.IsNullOrEmpty(LaunchPath)) return;
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = LaunchPath,
                    UseShellExecute = true
                });
                AppLogger.Write($"▶ Запуск {DisplayName}: {LaunchPath}");
            }
            catch (Exception ex)
            {
                AppLogger.Write($"❌ Не удалось запустить {DisplayName}: {ex.Message}");
                LaunchPath = null;
            }
        }
    }
}
