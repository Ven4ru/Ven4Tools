using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;
using Ven4Tools.Launcher.Models;
using Ven4Tools.Launcher.Services;
using Ven4Tools.Shared;

namespace Ven4Tools.Launcher
{
    public partial class MainWindow : Window
    {
        // Один переиспользуемый клиент: создание нового HttpClient на каждый запрос
        // исчерпывает сокеты. Таймаут — бесконечный, отдельные операции ограничиваем
        // через CancellationToken на месте вызова.
        private static readonly HttpClient _httpClient = CreateHttpClient();

        private static HttpClient CreateHttpClient()
        {
            return LauncherHttp.CreateClient(Timeout.InfiniteTimeSpan, "Ven4Tools-Launcher");
        }

        private NotifyIcon?          _notifyIcon;
        private bool                 _minimizeToTray = true;
        private string               _settingsPath;
        private string               _installPath = "";
        private string               _clientPath  = "";
        private List<ClientVersionInfo> _availableVersions = new();
        private ClientVersionInfo?   _selectedVersion;
        private bool                 _clientUpdateAvailable = false;
        private bool                 _detailsPanelOpen = false;
        private System.Diagnostics.Process? _clientProcess;
        // Слот долгих операций: скачивание/обновление клиента, тихое автообновление,
        // установка из локального архива, установка компонентов. Все они делят одну
        // полосу прогресса, одну строку статуса, одну кнопку «Отмена» и один каталог
        // установки, поэтому выполняются строго по одной — см. OperationGate.
        private readonly OperationGate _operations = new OperationGate();
        private UpdateBackgroundService? _updateService;
        private bool                 _backgroundUpdates = true;
        private bool                 _autostart         = false;
        private bool                 _startMinimized    = false;
        private bool                 _autoUpdateClient  = false;
        // Выбранный пользователем источник загрузки (переставляется в начало цепочки).
        private DownloadSource       _downloadSource    = DownloadSource.Auto;
        // Кэш последнего известного IP CDN из подписанного version.json (для IP-pinning).
        private string               _lastKnownCdnIp    = "";
        private SettingsWindow?      _settingsWindow;
        private readonly string      _dataFolderPath;
        private string MotionPreference => Path.Combine(_dataFolderPath, "reduce-motion");
        internal void SaveMotion(bool enabled)
        {
            try
            {
                if (enabled) File.Delete(MotionPreference);
                else
                {
                    Directory.CreateDirectory(_dataFolderPath);
                    File.WriteAllText(MotionPreference, "1");
                }
                MotionService.Enabled = enabled && Environment.GetEnvironmentVariable("VEN4TOOLS_REDUCE_MOTION") != "1";
            }
            catch (Exception ex) { AddLog(ex.Message); }
        }
        // Запросы на установку компонентов из setup отложены до первого видимого показа
        // окна: при автозапуске в трее (скрытое окно) UAC/прогресс не должны всплывать незаметно
        private bool                 _pendingSetupComponents = false;
        // Окна отчётов (крэш клиента / неуспешные установки) при старте показываются
        // модально; при автозапуске в трее (скрытое окно) — откладываются до первого
        // показа окна, чтобы модальный диалог не всплывал поверх скрытого владельца.
        private bool                 _pendingStartupReports = false;
        private readonly bool        _isUiTestMode;
        private string               _lastNotifiedLauncherVersion = "";
        private string               _lastNotifiedClientVersion   = "";
        private string               _lastNotifiedNotificationId  = "";
        private ToolStripMenuItem?   _trayItemAutostart;
        private ToolStripMenuItem?   _trayItemBgUpdates;
        private WatchdogService?     _watchdog;

        public MainWindow() : this(false) { }

        internal MainWindow(bool localInstall)
        {
            InitializeComponent();

            InitBanner();

            // Метка версии в сайдбаре — раньше был захардкожен литерал "LAUNCHER  2.1",
            // расходившийся с реальной версией сборки (Gap Analysis).
            var assemblyVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            txtLauncherVersionLabel.Text = assemblyVersion != null
                ? $"LAUNCHER  {assemblyVersion.Major}.{assemblyVersion.Minor}"
                : "LAUNCHER";
            // Сборка для Windows 10 без обновлений (без CET) — видно сразу, в том числе
            // на снимках экрана, которые присылают в поддержку.
            if (LauncherEdition.IsWin10Legacy)
                txtLauncherVersionLabel.Text += "  ·  WIN10";

            logExpander.Expanded += LogExpander_Expanded;
            MotionService.Enabled = Environment.GetEnvironmentVariable("VEN4TOOLS_REDUCE_MOTION") != "1";
            Loaded += (_, _) =>
            {
                MotionService.FadeIn(this);
                MotionService.Pulse(btnLaunchApp, 1.025, 220);
            };
            _isUiTestMode = Environment.GetEnvironmentVariable("VEN4TOOLS_UI_TEST") == "1";

            // Песочница UI-тестов: данные и клиент — СОСЕДНИЕ папки внутри корня теста.
            // Раньше данными был сам корень, а клиент — его подпапкой Install: для
            // InstallPathGuard это «клиент внутри папки данных», и любая запись в клиента
            // (починка «Исправить», установка) в тестовом режиме отменялась окном
            // «Небезопасный путь установки», которого тест не видит (06.11).
            string uiTestRoot = Environment.GetEnvironmentVariable("VEN4TOOLS_UI_TEST_ROOT")
                ?? Path.Combine(Path.GetTempPath(), "Ven4Tools.UI.Tests");
            string appData = _isUiTestMode
                ? Path.Combine(uiTestRoot, "Data")
                : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Ven4Tools");
            Directory.CreateDirectory(appData);
            _settingsPath   = Path.Combine(appData, "launcher_settings.json");
            _dataFolderPath = appData;
            MotionService.Enabled &= !File.Exists(MotionPreference);

            LoadSettings();
            if (!_isUiTestMode)
            {
                ApplyLauncherAppearance();
                Activated += (_, _) => ApplyLauncherAppearance();
            }
            // Флаг поведения из свежего подписанного манифеста сохраняется сразу:
            // выключатель должен пережить перезапуск, даже если CDN потом недоступен.
            LauncherFeatureFlags.Changed += () =>
            {
                try { Dispatcher.BeginInvoke(SaveSettings); } catch { /* завершение приложения */ }
            };
            if (_isUiTestMode)
                _minimizeToTray = false;
            if (!_isUiTestMode && !localInstall)
                CreateTrayIcon();

            if (string.IsNullOrEmpty(_installPath))
                _installPath = _isUiTestMode
                    ? Path.Combine(uiTestRoot, "Install")
                    : ResolveInitialInstallRoot();

            if (!_isUiTestMode)
                _installPath = LauncherPaths.SafeInstallRoot(_installPath, _dataFolderPath);
            _clientPath = ResolveClientPath();
            // Cleanup — ДО CreateDirectory: иначе target уже существует (пустым) к моменту
            // проверки, и восстановление .backup-* при прерванной установке никогда не сработает.
            if (!_isUiTestMode)
            {
                var cleanup = CleanupStaleInstallArtifacts(_clientPath);
                // Молчим, когда чистить было нечего (обычный запуск), — иначе строка
                // висела бы в журнале каждый раз и обесценивала бы сама себя. Зато
                // после прерванной установки пользователь наконец видит, что именно
                // лаунчер сделал с остатками, вместо необъяснимой тишины.
                if (cleanup.AnythingHappened)
                {
                    AddLog($"🧹 Остатки прерванной установки: восстановлено {cleanup.Restored}, удалено {cleanup.Removed}");
                }

                // Временные файлы прошлых запусков в %TEMP%: папки загрузок установщика
                // лаунчера (по 48 МБ на каждое самообновление), а после убитого процесса —
                // ещё и архив клиента, папки блочного обновления и починки. В фоне: обход
                // %TEMP% не должен задерживать окно.
                _ = Task.Run(() =>
                {
                    int removed = LauncherUpdateInstaller.CleanupStaleTempArtifacts(
                        Path.GetTempPath(), DateTime.UtcNow, TimeSpan.FromHours(6));
                    // Каталоги установщиков elevated-лаунчера лежат в %SystemRoot%\Temp;
                    // без прав администратора удаление там тихо не пройдёт — их уберёт
                    // следующий запуск с повышением или клиент (он всегда elevated).
                    removed += LauncherUpdateInstaller.CleanupStaleTempArtifacts(
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"),
                        DateTime.UtcNow, TimeSpan.FromHours(6));
                    if (removed > 0)
                        Services.LauncherLog.Write($"🧹 Удалены временные файлы прошлых запусков: {removed}");
                });
            }
            // Папку клиента здесь НЕ создаём. Раньше конструктор делал это
            // безусловно, и у каждого, кто лаунчер только запустил, появлялся пустой
            // каталог Ven4Tools_Client — с переездом умолчания в «Документы» этот
            // мусор стал попадать пользователю на глаза. Каталог создаётся тем, кто в
            // него пишет: TransactionalDirectoryInstaller при установке сам переносит
            // туда staging и корректно работает с несуществующим target.
            txtInstallPath.Text = _isUiTestMode ? @"C:\Ven4Tools-Test\Client" : _clientPath;

            // Начальное состояние главной кнопки выставляем синхронно по наличию клиента
            // на диске — ещё до сетевых проверок, чтобы не было заметного мигания
            // зелёной «Установить Ven4Tools» → «Загрузить/Запустить» (L3). quiet — без
            // записи в журнал, строку добавит последующий LoadVersionsAsync.
            if (!_isUiTestMode)
                CheckExistingClient(quiet: true);

            // Фоновый сервис запускается после установки _clientPath:
            // он читает путь клиента при первой проверке обновлений
            if (!_isUiTestMode && !localInstall)
                StartBackgroundService();

            // Состояние «Контролируемого доступа к папкам» — запрос WMI в фоне заранее,
            // чтобы предупреждение при выборе папки не ждало его на UI-потоке.
            if (!_isUiTestMode)
                _ = InstallLocationRisk.GetCfaStatusAsync();

            Loaded += async (s, e) =>
            {
                if (_isUiTestMode || localInstall)
                    return;

                // async void: исключение из любого шага стартовой последовательности
                // иначе уходило в DispatcherUnhandledException, а тот завершает лаунчер.
                try
                {
                    // Лаунчер запущен не из папки установки — предлагаем установить.
                    // Если пользователь согласился и установщик запущен — выходим.
                    var installSvc = new LauncherUpdateService(AddLog, _downloadSource);
                    if (await installSvc.OfferInstallationAsync())
                    {
                        ExitApplication();
                        return;
                    }

                    ReportLauncherUpdateResult();

                    // Остатки прерванного переноса клиента (см. MainWindow.Download.Move.cs)
                    // и подсказка, если клиент уже стоит в OneDrive или под CFA.
                    await RecoverInterruptedClientMoveAsync();
                    _ = ReportClientLocationRiskAsync();

                    // Свернуть в трей можно, только если значок в трее есть: иначе
                    // скрытое окно вернуть нечем (см. CanHideToTray).
                    bool startHidden = _startMinimized && CanHideToTray;

                    // Сборка для Windows 10 без обновлений: предложение обновить Windows —
                    // первым экраном, до компонентов и загрузки версий: от ответа зависит,
                    // какой клиент ставить.
                    if (RunWin10LegacyStartup(startHidden))
                    {
                        ExitApplication();
                        return;
                    }

                    if (startHidden)
                    {
                        // Окно скрыто (автозапуск в трее) — не запускаем установку выбранных
                        // в setup компонентов незаметно. Откладываем до первого показа окна
                        // из трея, где UAC-диалоги и прогресс будут видны пользователю.
                        Hide();
                        _pendingSetupComponents = true;
                    }
                    else
                    {
                        await ProcessSetupComponentRequestsAsync();
                    }
                    await LoadVersionsAsync();
                    if (_continuation != null && !_autoInstallClientAfterVersions) await ContinueClientUpdateAsync();
                    if (_autoInstallClientAfterVersions)
                        await AutoInstallClientAsync();
                    await CheckComponentsAutoAsync();

                    // Модальные отчёты не показываем поверх скрытого окна (автозапуск в
                    // трее) — откладываем до первого показа из трея (см. ShowWindow).
                    if (startHidden)
                        _pendingStartupReports = true;
                    else
                        ShowStartupReports();
                }
                catch (Exception ex)
                {
                    AddLog($"❌ Ошибка при запуске лаунчера: {ex.Message}");
                }
            };
        }

        /// <summary>
        /// Папка установленного клиента. Обычно это <c>&lt;папка установки&gt;\Ven4Tools_Client</c>,
        /// но «Найти клиент на диске» умеет привязать лаунчер к папке с любым именем
        /// (скажем, <c>D:\Games\MyVen4Tools</c>). Раньше в настройки писалась только папка
        /// установки, а этот путь пересобирался при каждом старте по шаблону — то есть
        /// привязка жила ровно до перезапуска лаунчера, после чего клиент «пропадал» и
        /// его предлагалось скачать заново.
        ///
        /// Сохранённый путь всё равно перепроверяется: файл настроек можно отредактировать
        /// руками, а по этому пути идут рекурсивное удаление («Удалить клиент») и
        /// транзакционная установка, которая целиком заменяет каталог.
        /// </summary>
        private string ResolveClientPath()
        {
            string derived = Path.Combine(_installPath, "Ven4Tools_Client");
            if (_isUiTestMode || string.IsNullOrWhiteSpace(_clientPath)) return derived;

            if (!InstallPathGuard.IsClientPathSafe(_clientPath, _dataFolderPath))
            {
                AddLog($"⚠️ Сохранённая папка клиента небезопасна ({_clientPath}) — возвращаюсь к {derived}");
                return derived;
            }

            return _clientPath;
        }

        /// <summary>
        /// Куда ставить клиент, когда в настройках пути ещё нет (первый запуск).
        /// По умолчанию — %LocalAppData%\Programs\Ven4Tools (см.
        /// <see cref="LauncherPaths.DefaultInstallRoot"/>): вне OneDrive и вне папок под
        /// «Контролируемым доступом к папкам» Defender, без UAC.
        ///
        /// Прежние умолчания не должны «терять» рабочую копию у того, у кого настройки
        /// не сохранились (битый или удалённый launcher_settings.json): уже
        /// установленный клиент рядом с exe лаунчера (так работали версии до 3.x) или
        /// в «Документах» (умолчание до 3.12) остаётся на своём месте. Перенести его
        /// можно кнопкой «Перенести клиент» в настройках — сам по себе он не переезжает.
        /// </summary>
        private static string ResolveInitialInstallRoot()
        {
            string legacyRoot = AppDomain.CurrentDomain.BaseDirectory;
            try
            {
                if (InstallPathGuard.IsClientPathSafe(Path.Combine(legacyRoot, LauncherPaths.ClientFolderName),
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ven4Tools")) &&
                    File.Exists(Path.Combine(legacyRoot, LauncherPaths.ClientFolderName, LauncherPaths.ClientExeName)))
                    return legacyRoot;
            }
            catch { /* путь недоступен — идём дальше */ }

            try
            {
                // Без SpecialFolderOption.Create: здесь только проверка, есть ли там
                // клиент, — создавать «Документы» ради неё незачем.
                string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                if (!string.IsNullOrWhiteSpace(documents) &&
                    File.Exists(Path.Combine(documents, LauncherPaths.ClientFolderName, LauncherPaths.ClientExeName)))
                    return documents;
            }
            catch { /* перенаправление на недоступный диск и т.п. — новое умолчание ниже */ }

            // Саму папку здесь не создаём (см. комментарий в конструкторе): она
            // появится вместе с первой установкой клиента.
            return LauncherPaths.DefaultInstallRoot;
        }

        // Показ отложенных модальных отчётов при старте: крэш клиента и неуспешные
        // установки. Вызывается сразу (окно видимо) либо из ShowWindow при первом
        // раскрытии окна из трея (окно было скрыто при автозапуске).
        private void ShowStartupReports()
        {
            // Параноидальный режим клиента обещает блокировать отправку отчётов.
            // Оба окна ниже предлагают опубликовать данные ПУБЛИЧНЫМ issue на GitHub —
            // ровно то, чего пользователь этим режимом и не хочет. Отложенный краш-отчёт
            // при этом удаляем: клиент делает то же самое при своём старте, но лаунчер
            // обычно доходит до файла раньше, и без этого файл дожидался бы момента,
            // когда режим выключат.
            if (ClientPrivacySettings.IsParanoidMode())
            {
                try { System.IO.File.Delete(LauncherPaths.CrashReportPath); } catch { }
                // То же самое для журнала неудачных установок: его записи предлагаются
                // к публикации тем же ПУБЛИЧНЫМ issue и содержат название с
                // идентификатором приложения, которые у добавленного вручную
                // приложения берутся из имени файла установщика и вполне могут
                // содержать имя пользователя. Раньше журнал переживал включение
                // режима и всплывал при первом запуске с выключенным. Файл не
                // удаляем — его читает клиент для списка «Повторить».
                MarkAllInstallFailuresReported();
                AddLog("🔒 Отчёты клиента не предлагаются: включён параноидальный режим");
                return;
            }

            // Раньше этот метод не оставлял о себе ни строчки: показал окна или нет,
            // почему нет — узнать было нечем. Отчёты о сбоях появляются у пользователя
            // редко и не по команде, поэтому «ничего не произошло» тут неотличимо от
            // «файл не разобрался» без единого следа.
            var crash = ReadCrashReport();
            if (crash != null && !crash.Reported)
            {
                AddLog($"🐛 Клиент завершился с ошибкой ({crash.ExceptionType}) — показываю отчёт");
                var win = new CrashReportWindow(crash) { Owner = this };
                win.ShowDialog();
            }
            else if (crash != null)
            {
                AddLog("🐛 Отчёт о сбое клиента уже был показан ранее — пропускаю");
            }

            var failures = ReadInstallFailures();
            if (failures.Count > 0)
            {
                AddLog($"📋 Неудачных установок в журнале клиента: {failures.Count} — показываю отчёт");
                var win = new InstallReportWindow(failures) { Owner = this };
                win.ShowDialog();
            }
        }

        // Единая точка входа во все долгие операции: либо занимаем слот, либо объясняем,
        // какая именно операция сейчас выполняется. Раньше каждая точка входа решала это
        // сама (а «Установить компоненты» и «Загрузить/Обновить клиент» — не решали
        // вовсе), из-за чего вторая операция перехватывала общий источник отмены у
        // первой. Возвращённую аренду обязан освободить вызывающий (using).
        // silent — путь без пользователя (тихое автообновление, установка компонентов из
        // setup): модальное окно там показывать нельзя, ограничиваемся журналом.
        private OperationLease? TryBeginOperation(string name, TimeSpan timeout, bool silent = false)
        {
            var lease = _operations.TryBegin(name, timeout);
            if (lease != null)
                return lease;

            string busy = _operations.CurrentOperation ?? "другая операция";
            AddLog($"⏳ «{name}»: сейчас выполняется «{busy}» — операция отложена");
            if (!silent)
                MessageBox.Show(
                    $"Сейчас выполняется другая операция: {busy}.\n\n" +
                    "Дождитесь её завершения и повторите.",
                    "Лаунчер занят", MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }

        private void LogExpander_Expanded(object sender, RoutedEventArgs e) =>
            MotionService.FadeIn(txtLog, 180);

        private sealed class LauncherSettings
        {
            public bool    MinimizeToTray              { get; set; } = true;
            public string? InstallPath                 { get; set; }
            // Папка клиента отдельно от папки установки: «Найти клиент на диске»
            // может привязать лаунчер к каталогу с произвольным именем (см. ResolveClientPath).
            public string? ClientPath                  { get; set; }
            public bool    BackgroundUpdates           { get; set; } = true;
            public bool    Autostart                   { get; set; }
            public bool    StartMinimized              { get; set; }
            public bool    AutoUpdateClient             { get; set; }
            public DownloadSource DownloadSource        { get; set; } = DownloadSource.Auto;
            public string? LastKnownCdnIp               { get; set; }
            public string? LastNotifiedLauncherVersion { get; set; }
            public string? LastNotifiedClientVersion   { get; set; }
            public string? LastNotifiedNotificationId  { get; set; }
            // Не скачивать фоновые обновления по лимитному подключению (Л10).
            public bool    DeferUpdatesOnMetered       { get; set; } = true;
            // Последнее подтверждённое подписью значение флага манифеста
            // launcher_flags.stall_detection (null — манифест ещё не получали).
            public bool?   LauncherFlagStallDetection  { get; set; }
        }
    }
}
