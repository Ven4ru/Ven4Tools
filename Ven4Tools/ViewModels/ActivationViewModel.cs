using System;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Ven4Tools.Helpers;
using Ven4Tools.Services;

namespace Ven4Tools.ViewModels
{
    /// <summary>
    /// Вкладка «Лицензия» — только показ состояния активации Windows и Office:
    /// клиент ничего не активирует и на инструменты активации не ссылается.
    /// Перенесено из code-behind при MVVM-миграции
    /// (2026-08-25, четвёртая вкладка после DebloaterTab/HistoryTab/AboutTab),
    /// поведение не менялось — кроме способа попасть в UI-поток: у ViewModel нет
    /// собственного Dispatcher, используется Application.Current.Dispatcher.
    /// </summary>
    public sealed class ActivationViewModel : ViewModelBase
    {
        private static readonly TimeSpan OfficeCheckTimeout = TimeSpan.FromSeconds(30);

        // Предел одного WMI-запроса SoftwareLicensingProduct. Раньше его не было: при
        // зависшей службе защиты ПО (sppsvc) или повреждённом WMI запрос ждал бесконечно,
        // вкладка стояла в «Проверка...», а кнопка «Проверить статус» не включалась.
        internal static readonly TimeSpan LicensingQueryTimeout = TimeSpan.FromSeconds(30);

        // Общий предел проверки Windows — страховка поверх таймаута запроса: даже если WMI
        // не отпустит поток, кнопка снова включится, а не останется выключенной навсегда.
        private static readonly TimeSpan WindowsCheckTimeout = TimeSpan.FromSeconds(45);

        private const string CheckNotFinishedText = "⚠️ Проверка не завершилась";

        private string _windowsStatusText = "Проверка...";
        public string WindowsStatusText { get => _windowsStatusText; private set => SetField(ref _windowsStatusText, value); }

        // Цвет статуса до первой реальной проверки. Раньше был захардкожен белым (#FFFFFFFF),
        // из-за чего «Проверка...» становилась невидимой в светлой теме — в XAML вкладки
        // статусы всегда были Foreground="{DynamicResource TextPrimary}". Берём тот же
        // темизированный ресурс; белый остаётся фолбэком, если Application ещё нет
        // (юнит-тесты) или ресурс не задан.
        //
        // Хранится КЛЮЧ темы, а не готовая кисть: BrushResolver делает разовый
        // TryFindResource, и запомненная кисть осталась бы цвета той темы, что была
        // активна в момент проверки статуса. Проверка выполняется один раз при
        // открытии вкладки, поэтому без ключа надпись «✅ Активирована» пережила бы
        // любое число переключений темы в исходном цвете.
        private string _windowsStatusBrushKey = "TextPrimary";
        private Brush _windowsStatusBrushFallback = Brushes.White;
        public Brush WindowsStatusBrush => BrushResolver.Resolve(_windowsStatusBrushKey, _windowsStatusBrushFallback);

        private string _officeStatusText = "Проверка...";
        public string OfficeStatusText { get => _officeStatusText; private set => SetField(ref _officeStatusText, value); }

        private string _officeStatusBrushKey = "TextPrimary";
        private Brush _officeStatusBrushFallback = Brushes.White;
        public Brush OfficeStatusBrush => BrushResolver.Resolve(_officeStatusBrushKey, _officeStatusBrushFallback);

        private void SetWindowsStatusBrush(string themeKey, Brush fallback)
        {
            _windowsStatusBrushKey = themeKey;
            _windowsStatusBrushFallback = fallback;
            OnPropertyChanged(nameof(WindowsStatusBrush));
        }

        private void SetOfficeStatusBrush(string themeKey, Brush fallback)
        {
            _officeStatusBrushKey = themeKey;
            _officeStatusBrushFallback = fallback;
            OnPropertyChanged(nameof(OfficeStatusBrush));
        }

        /// <summary>Перечитать оба цвета статуса по прежним ключам после смены темы.</summary>
        private void RefreshThemeBrushes()
        {
            OnPropertyChanged(nameof(WindowsStatusBrush));
            OnPropertyChanged(nameof(OfficeStatusBrush));
        }

        private bool _isCheckingStatus;
        public bool IsCheckingStatus
        {
            get => _isCheckingStatus;
            private set { if (SetField(ref _isCheckingStatus, value)) CheckStatusCommand.RaiseCanExecuteChanged(); }
        }

        /// <summary>
        /// Office не найден ни одним способом проверки — карточка Office показывает пояснение,
        /// где его установить, вместо пустого «нет данных».
        /// </summary>
        private bool _isOfficeMissing;
        public bool IsOfficeMissing { get => _isOfficeMissing; private set => SetField(ref _isOfficeMissing, value); }

        /// <summary>
        /// Проверка статуса. Параметр — какая карточка просит: "windows" или "office" проверяет
        /// только своё, без параметра — обе (так было до разделения раздела на две карточки).
        /// Одна команда, а не две: вкладка по-прежнему только показывает состояние, и тест
        /// «нет команд активации» закрепляет ровно одну команду.
        /// </summary>
        public RelayCommand CheckStatusCommand { get; }

        public ActivationViewModel()
        {
            CheckStatusCommand = RelayCommand.FromAsync(async p => await RunCheckStatusAsync(p as string), _ => !IsCheckingStatus);

            // Цвета статусов держат ключ темы, но перечитать его должен кто-то
            // извне. Отписки нет: экземпляр ViewModel вкладки один на весь сеанс.
            ThemeService.ThemeChanged += RefreshThemeBrushes;
        }

        private async Task RunCheckStatusAsync(string? scope)
        {
            // Вкладка запускает проверку при каждом показе — две сразу не нужны.
            if (IsCheckingStatus) return;
            IsCheckingStatus = true;
            try
            {
                bool windows = scope is null || string.Equals(scope, "windows", StringComparison.OrdinalIgnoreCase);
                bool office = scope is null || string.Equals(scope, "office", StringComparison.OrdinalIgnoreCase);
                await CheckActivationStatusCoreAsync(windows, office);
                AppLogger.Write("🔄 Статус активации обновлён");
            }
            catch (Exception ex)
            {
                AppLogger.Write($"❌ Ошибка: {ex.Message}");
            }
            finally
            {
                IsCheckingStatus = false;
            }
        }

        /// <summary>
        /// Проверка при показе вкладки. Тот же гейт, что у кнопки: раньше показ вкладки
        /// шёл мимо него, и переключение вкладок туда-обратно или нажатие «Проверить
        /// статус» во время проверки запускали несколько WMI-запросов и OSPP.VBS внахлёст.
        /// </summary>
        public async Task CheckActivationStatusAsync()
        {
            if (IsCheckingStatus) return;
            IsCheckingStatus = true;
            try { await CheckActivationStatusCoreAsync(windows: true, office: true); }
            finally { IsCheckingStatus = false; }
        }

        private async Task CheckActivationStatusCoreAsync(bool windows, bool office)
        {
            try
            {
                if (windows) WindowsStatusText = "Проверка...";
                if (office) OfficeStatusText = "Проверка...";

                if (windows)
                {
                    try
                    {
                        await Task.Run(CheckWindowsLicense).WaitAsync(WindowsCheckTimeout);
                    }
                    catch (TimeoutException)
                    {
                        // Поток WMI так и не вернулся: показываем, что проверка не
                        // завершилась, и отпускаем кнопку «Проверить статус».
                        SetWindowsCheckNotFinished();
                    }
                }

                // Task.Run обязателен, хотя метод и async: асинхронно в нём только
                // чтение вывода OSPP.VBS, а запасные пути — WMI-запрос
                // SoftwareLicensingProduct (секунды, а то и десятки) и реестр — идут
                // синхронно. Без пула потоков они выполнялись на UI-потоке при каждом
                // открытии вкладки там, где OSPP.VBS нет, — окно замирало, а heartbeat
                // для watchdog'а лаунчера на это время переставал писаться. Статусы
                // метод выставляет сам через Dispatcher (SetOfficeStatusOnUI).
                if (office) await Task.Run(CheckOfficeActivationAsync);
            }
            catch (Exception ex)
            {
                AppLogger.Write($"❌ Ошибка проверки статуса: {ex.Message}");
            }
        }

        private void SetWindowsCheckNotFinished()
        {
            WindowsStatusText = CheckNotFinishedText;
            SetWindowsStatusBrush("StatusWarning", Brushes.Orange);
            AppLogger.Write("⚠️ Проверка лицензии Windows не уложилась во время");
        }

        // Выполняется в пуле потоков; статусы выставляет через Dispatcher.
        private void CheckWindowsLicense()
        {
            try
            {
                using (var searcher = CreateLicensingSearcher())
                using (var results = searcher.Get())
                {
                    foreach (ManagementBaseObject obj in results)
                    using (obj)
                    {
                        int status = Convert.ToInt32(obj["LicenseStatus"]);
                        string name = obj["Name"]?.ToString() ?? "";

                        if (name.Contains("Windows", StringComparison.OrdinalIgnoreCase))
                        {
                            var (text, activated) = DescribeWindowsLicense(status);
                            Application.Current?.Dispatcher.Invoke(() =>
                            {
                                WindowsStatusText = text;
                                switch (activated)
                                {
                                    case true:  SetWindowsStatusBrush("StatusSuccess", Brushes.LightGreen); break;
                                    case false: SetWindowsStatusBrush("StatusDanger", Brushes.LightCoral); break;
                                    default:    SetWindowsStatusBrush("StatusWarning", Brushes.Orange); break;
                                }
                            });
                            return;
                        }
                    }
                }
                Application.Current?.Dispatcher.Invoke(() =>
                {
                    WindowsStatusText = "⚠️ Не обнаружена";
                    SetWindowsStatusBrush("StatusWarning", Brushes.Orange);
                });
            }
            catch (ManagementException ex) when (ex.ErrorCode == ManagementStatus.Timedout)
            {
                Application.Current?.Dispatcher.Invoke(SetWindowsCheckNotFinished);
            }
            catch (Exception ex)
            {
                Application.Current?.Dispatcher.Invoke(() =>
                {
                    WindowsStatusText = "⚠️ Ошибка";
                    SetWindowsStatusBrush("StatusWarning", Brushes.Orange);
                    AppLogger.Write($"❌ Ошибка проверки Windows: {ex.Message}");
                });
            }
        }

        private async Task CheckOfficeActivationAsync()
        {
            try
            {
                // OSPP.VBS — официальный инструмент проверки лицензии Office (2010–2024, 365)
                string[] osppPaths =
                {
                    @"C:\Program Files\Microsoft Office\Office16\OSPP.VBS",
                    @"C:\Program Files (x86)\Microsoft Office\Office16\OSPP.VBS",
                    @"C:\Program Files\Microsoft Office\Office15\OSPP.VBS",
                    @"C:\Program Files (x86)\Microsoft Office\Office15\OSPP.VBS",
                    @"C:\Program Files\Microsoft Office\Office14\OSPP.VBS",
                    @"C:\Program Files (x86)\Microsoft Office\Office14\OSPP.VBS",
                };

                string? osppPath = null;
                foreach (var p in osppPaths)
                    if (File.Exists(p)) { osppPath = p; break; }

                if (osppPath != null)
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = TrustedExecutablePaths.CScriptExe,
                        Arguments = $"//NoLogo \"{osppPath}\" /dstatus",
                        RedirectStandardOutput = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };

                    // Таймаут: раньше WaitForExit() был без ограничения — зависший OSPP.VBS
                    // (повреждённая установка Office/недоступный KMS-хост) держал вкладку
                    // в «Проверка...» бесконечно, кнопка «Проверить статус» не разблокировалась.
                    string output;
                    using var timeoutCts = new CancellationTokenSource(OfficeCheckTimeout);
                    using (var proc = Process.Start(psi)!)
                    {
                        using var reg = timeoutCts.Token.Register(() =>
                            { try { proc.Kill(entireProcessTree: true); } catch { } });
                        try
                        {
                            output = await proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                            await proc.WaitForExitAsync(timeoutCts.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            SetOfficeStatusOnUI(CheckNotFinishedText, null);
                            return;
                        }
                    }

                    bool hasProducts = output.Contains("SKU ID") || output.Contains("LICENSE NAME");
                    if (!hasProducts)
                    {
                        // Microsoft 365 со входом по учётной записи OSPP.VBS не показывает,
                        // а раздел «Office» его видит — спрашиваем тот же источник.
                        bool officeFound = new OfficeInstallationService().Detect().Kind != OfficeInstallationKind.NotFound;
                        SetOfficeStatusOnUI(officeFound ? "⚠️ Статус неизвестен" : "❓ Office не обнаружен", null);
                        return;
                    }

                    if (output.Contains("---LICENSED---"))
                        SetOfficeStatusOnUI("✅ Активирован", true);
                    else if (output.Contains("---UNLICENSED---") || output.Contains("NON_GENUINE"))
                        SetOfficeStatusOnUI("❌ Не активирован", false);
                    else if (output.Contains("OOB_GRACE") || output.Contains("NOTIFICATION"))
                        SetOfficeStatusOnUI("⚠️ Пробный период", null);
                    else
                        SetOfficeStatusOnUI("⚠️ Статус неопределён", null);
                    return;
                }

                // Запасной вариант: WMI SoftwareLicensingProduct
                using var searcher = CreateLicensingSearcher();
                using var results = searcher.Get();
                foreach (ManagementBaseObject obj in results)
                using (obj)
                {
                    string name = obj["Name"]?.ToString() ?? "";
                    if (name.Contains("Windows", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (name.Contains("Office", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Microsoft 365", StringComparison.OrdinalIgnoreCase))
                    {
                        int status = Convert.ToInt32(obj["LicenseStatus"]);
                        // Пробные периоды (2, 3, 6) — как в ветке OSPP выше, а не «не активирован».
                        if (status is 2 or 3 or 6) SetOfficeStatusOnUI("⚠️ Пробный период", null);
                        else SetOfficeStatusOnUI(status == 1 ? "✅ Активирован" : "❌ Не активирован", status == 1);
                        return;
                    }
                }

                // Финальный фоллбэк: просто проверяем установлен ли Office
                string[] regPaths =
                {
                    @"SOFTWARE\Microsoft\Office\ClickToRun\Configuration",
                    @"SOFTWARE\Microsoft\Office\16.0\Common\Licensing",
                    @"SOFTWARE\Microsoft\Office\15.0\Common\Licensing",
                };
                bool installed = false;
                foreach (var regPath in regPaths)
                {
                    using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(regPath);
                    if (key != null) { installed = true; break; }
                }

                SetOfficeStatusOnUI(installed ? "⚠️ Статус неизвестен" : "❓ Office не обнаружен", null);
            }
            catch (ManagementException ex) when (ex.ErrorCode == ManagementStatus.Timedout)
            {
                SetOfficeStatusOnUI(CheckNotFinishedText, null);
            }
            catch (Exception ex)
            {
                Application.Current?.Dispatcher.Invoke(() =>
                {
                    OfficeStatusText = "⚠️ Ошибка";
                    IsOfficeMissing = false;
                    SetOfficeStatusBrush("StatusWarning", Brushes.Orange);
                    AppLogger.Write($"❌ Ошибка проверки Office: {ex.Message}");
                });
            }
        }

        /// <summary>
        /// Текст и цвет по коду LicenseStatus из SoftwareLicensingProduct. Раньше различались
        /// только 1 и 0, а всё остальное становилось «⚠️ Неизвестно» — в том числе 5
        /// («уведомление»: срок активации истёк, Windows не активирована — самый частый случай
        /// на практике) и пробные периоды. activated: true — зелёный, false — красный,
        /// null — жёлтый (не ошибка, но и не активирована окончательно).
        /// </summary>
        internal static (string Text, bool? Activated) DescribeWindowsLicense(int status) => status switch
        {
            1 => ("✅ Активирована", true),
            0 => ("❌ Не активирована", false),
            5 => ("❌ Не активирована — Windows показывает напоминания об активации", false),
            4 => ("❌ Не прошла проверку подлинности", false),
            2 or 3 or 6 => ("⚠️ Пробный период — активация ещё не выполнена", null),
            _ => ("⚠️ Неизвестно", null)
        };

        private void SetOfficeStatusOnUI(string text, bool? isActivated)
        {
            Application.Current?.Dispatcher.Invoke(() =>
            {
                OfficeStatusText = text;
                IsOfficeMissing = text == "❓ Office не обнаружен";
                switch (isActivated)
                {
                    case true:  SetOfficeStatusBrush("StatusSuccess", Brushes.LightGreen); break;
                    case false: SetOfficeStatusBrush("StatusDanger", Brushes.LightCoral); break;
                    default:    SetOfficeStatusBrush("StatusWarning", Brushes.Orange); break;
                }
            });
        }

        // Единый WMI-запрос лицензий (Windows и Office) — используется при проверке
        // статуса активации и в запасном варианте для Office.
        // С таймаутом: зависший WMI бросает ManagementException(Timedout), а не держит поток.
        internal static ManagementObjectSearcher CreateLicensingSearcher()
        {
            var searcher = new ManagementObjectSearcher(
                "SELECT LicenseStatus, Name FROM SoftwareLicensingProduct WHERE PartialProductKey IS NOT NULL");
            searcher.Options.Timeout = LicensingQueryTimeout;
            return searcher;
        }
    }
}
