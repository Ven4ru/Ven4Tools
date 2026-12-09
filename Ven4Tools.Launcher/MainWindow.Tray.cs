using System;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;
using Ven4Tools.Launcher.Models;
using Ven4Tools.Launcher.Services;
using Ven4Tools.Shared;

namespace Ven4Tools.Launcher
{
    public partial class MainWindow
    {
        private void CreateTrayIcon()
        {
            try
            {
                var icon = System.Drawing.Icon.ExtractAssociatedIcon(System.Windows.Forms.Application.ExecutablePath);
                _notifyIcon = new NotifyIcon
                {
                    Icon    = icon ?? System.Drawing.SystemIcons.Application,
                    Visible = true,
                    Text    = "Ven4Tools Launcher"
                };

                _trayItemAutostart = new ToolStripMenuItem(Tr("Запускать при старте Windows"))
                {
                    Checked      = GetAutostart(),
                    CheckOnClick = true
                };
                _trayItemAutostart.CheckedChanged += (s, e) =>
                {
                    _autostart = _trayItemAutostart.Checked;
                    SetAutostart(_autostart);
                    SaveSettings();
                    Dispatcher.Invoke(SyncSettingsWindow);
                };

                _trayItemBgUpdates = new ToolStripMenuItem(Tr("Проверять обновления в фоне"))
                {
                    Checked      = _backgroundUpdates,
                    CheckOnClick = true
                };
                _trayItemBgUpdates.CheckedChanged += (s, e) =>
                {
                    _backgroundUpdates = _trayItemBgUpdates.Checked;
                    if (_backgroundUpdates)
                        _updateService?.Start();
                    else
                        _updateService?.Stop();
                    SaveSettings();
                    Dispatcher.Invoke(SyncSettingsWindow);
                };

                var itemAutostart = _trayItemAutostart;
                var itemBgUpdates = _trayItemBgUpdates;

                var contextMenu = new ContextMenuStrip();
                contextMenu.Items.Add(Tr("Показать окно"), null, (s, e) => Dispatcher.Invoke(ShowWindow));
                contextMenu.Items.Add(Tr("Проверить обновления"), null, (s, e) =>
                {
                    // Единый путь ручной проверки — тот же, что кнопка «Проверить
                    // обновления» в окне (BtnCheckUpdates_Click → CheckForUpdatesAsync):
                    // перезагрузка списка версий клиента + проверка обновления лаунчера.
                    // Раньше здесь дополнительно вызывался _updateService.CheckNowAsync() —
                    // второй независимый механизм проверки того же обновления лаунчера,
                    // из-за чего уведомление могло показаться дважды / рассинхронизироваться (L6).
                    _ = Dispatcher.InvokeAsync(async () => await CheckForUpdatesAsync());
                });
                contextMenu.Items.Add("-");
                contextMenu.Items.Add(itemAutostart);
                contextMenu.Items.Add(itemBgUpdates);
                contextMenu.Items.Add("-");
                contextMenu.Items.Add(Tr("Выход"), null, (s, e) => ExitApplication());

                _notifyIcon.ContextMenuStrip = contextMenu;
                _notifyIcon.DoubleClick      += (s, e) => Dispatcher.Invoke(ShowWindow);
                _notifyIcon.BalloonTipClicked += (s, e) => Dispatcher.Invoke(ShowWindow);

                // Значок убирается и тогда, когда процесс завершается мимо ExitApplication
                // (Shutdown(1) после необработанного исключения в App.OnDispatcherException):
                // иначе в трее оставался «мёртвый» значок до наведения мыши.
                Closed += (_, _) => _notifyIcon?.Dispose();
            }
            catch (Exception ex)
            {
                AddLog($"⚠️ Ошибка создания иконки в трее: {ex.Message}");
                // Значок без меню и без двойного щелчка вернуть окно не может. Пусть
                // лучше его не будет вовсе: тогда крестик и «запуск свёрнутым» не прячут
                // окно в трей (см. CanHideToTray), а процесс не становится невидимым.
                try { _notifyIcon?.Dispose(); } catch { }
                _notifyIcon = null;
            }
        }

        private void StartBackgroundService()
        {
            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            var launcherVersion = ver != null
                ? $"{ver.Major}.{ver.Minor}.{ver.Build}"
                : "0.0.0";

            _updateService = new UpdateBackgroundService(launcherVersion, () => _clientPath, AddLog)
            {
                LastNotifiedLauncherVersion = _lastNotifiedLauncherVersion,
                LastNotifiedClientVersion   = _lastNotifiedClientVersion,
                LastNotifiedNotificationId  = _lastNotifiedNotificationId
            };

            _updateService.UpdateAvailable += OnUpdateAvailable;
            // Повторная попытка автообновления клиента, отложенного на прошлом тике
            // (клиент был запущен, лаунчер занят, сбой сети). Без уведомления — о
            // версии пользователю уже сообщили; TriggerAutoClientUpdateAsync сам
            // ничего не делает, если автоматический режим выключен.
            _updateService.ClientUpdateStillPending += info =>
            {
                try
                {
                    Dispatcher.Invoke(() => { _ = TriggerAutoClientUpdateAsync(info.LatestVersion ?? ""); });
                }
                catch { } // Dispatcher может быть выключен при завершении приложения
            };

            _updateService.WingetUpgradeCountChanged += count =>
            {
                Dispatcher.Invoke(() =>
                {
                    // Счётчик относится к обновлениям winget-пакетов в целом, а не к
                    // самому Ven4Tools — уточняем текст, чтобы не вводить в заблуждение (L5).
                    if (_notifyIcon != null && count > 0)
                        _notifyIcon.Text = Tr($"Ven4Tools · winget: {count} обновл.");
                    else if (_notifyIcon != null)
                        _notifyIcon.Text = "Ven4Tools Launcher";
                });
            };

            _updateService.NotificationAvailable += notif =>
            {
                Dispatcher.Invoke(() =>
                {
                    _lastNotifiedNotificationId = notif.Id;
                    SaveSettings();

                    // Заголовок/тип уведомления подписаны в notifications.json (ECDSA), но
                    // раньше игнорировались — балон всегда показывал "Ven4Tools"/Info,
                    // хотя содержимое уже несёт нужные данные (Gap Analysis).
                    // Уведомление приходит с сервера, а не с программой: в языковом пакете его
                    // текста нет. Английский вариант — в самом уведомлении, если его написали.
                    bool english = LauncherLanguage.Current == Ven4Tools.Localization.AppLanguage.English;
                    string message = english && !string.IsNullOrWhiteSpace(notif.MessageEn) ? notif.MessageEn : notif.Message;
                    string notifTitle = english && !string.IsNullOrWhiteSpace(notif.TitleEn) ? notif.TitleEn : notif.Title;
                    string title = string.IsNullOrWhiteSpace(notifTitle) ? "Ven4Tools" : notifTitle;
                    ToolTipIcon icon = notif.Type?.ToLowerInvariant() switch
                    {
                        "warning" => ToolTipIcon.Warning,
                        "error"   => ToolTipIcon.Error,
                        _         => ToolTipIcon.Info
                    };
                    _notifyIcon?.ShowBalloonTip(8000, title, message, icon);
                    AddLog($"📢 Уведомление: {message}");
                });
            };

            if (_backgroundUpdates)
                _updateService.Start();
        }

        private void OnUpdateAvailable(string type, UpdateInfo info)
        {
            // Все операции — на UI-потоке: и запись полей, и SaveSettings, и UI-обновления.
            // Это устраняет race condition с ThreadPool-потоком таймера.
            try
            {
                Dispatcher.Invoke(() =>
                {
                    if (type == "launcher") _lastNotifiedLauncherVersion = info.LatestVersion ?? "";
                    else                    _lastNotifiedClientVersion   = info.LatestVersion ?? "";
                    SaveSettings();

                    string title = type == "launcher"
                        ? $"Обновление лаунчера {info.LatestVersion}"
                        : $"Новая версия Ven4Tools {info.LatestVersion}";

                    string notes = ReleaseNotesText.ForLanguage(info.ReleaseNotes, LauncherLanguage.Current) ?? "Подробности — в окне лаунчера.";
                    notes = Regex.Replace(notes, @"[#*`\-]", "").Trim();
                    if (notes.Length > 250) notes = notes.Substring(0, 247) + "...";

                    AddLog($"🔔 {title}");
                    AddLog($"   {notes.Replace('\n', ' ')}");

                    _notifyIcon?.ShowBalloonTip(
                        8000,
                        Tr(title),
                        Tr($"v{info.CurrentVersion} → v{info.LatestVersion}\n\n{notes}"),
                        ToolTipIcon.Info);

                    if (type == "launcher")
                        btnInstallUpdate.Visibility = Visibility.Visible;
                    else
                        _ = TriggerAutoClientUpdateAsync(info.LatestVersion ?? "");
                });
            }
            catch { } // Dispatcher может быть выключен при завершении приложения
        }

        // Тихое обновление клиента при включённом автоматическом режиме. Список версий
        // на момент фонового обнаружения (UpdateBackgroundService.CheckClientAsync)
        // мог не содержать CDN-подстановки — перезагружаем тем же путём, что и ручная
        // проверка, чтобы получить актуальный ClientVersionInfo с FallbackUrl/ExpectedSha256.
        private async Task TriggerAutoClientUpdateAsync(string latestVersion)
        {
            if (!_autoUpdateClient) return;

            // Лимитное подключение (модем, мобильная точка доступа) — фоновое скачивание
            // ждёт безлимитной сети. Ручное обновление идёт мимо этой ветки.
            if (await DeferBackgroundDownloadIfMeteredAsync(latestVersion)) return;

            // Слот занимаем сразу и держим до конца: раньше здесь была проверка
            // «занято?» БЕЗ резервирования, и в окно между ней, перезагрузкой списка
            // версий и стартом скачивания успевала влезть другая операция. Отказ —
            // не ошибка: попробуем на следующем тике фоновой проверки.
            using var lease = TryBeginOperation(
                "Автоматическое обновление клиента", TimeSpan.FromMinutes(30), silent: true);
            if (lease == null) return;

            // Тихое автообновление не должно показывать модальные диалоги «ниоткуда»,
            // пока лаунчер свёрнут в трей. Если клиент запущен — переустановить его
            // файлы нельзя, а спрашивать разрешение закрыть его блокирующим окном в
            // фоне — плохой UX. Откладываем до следующего тика фоновой проверки или до
            // ручного запуска пользователем (DownloadVersionAsync тоже страхует от
            // гонки: клиент мог запуститься между этой проверкой и установкой).
            if (IsClientRunning())
            {
                AddLog($"ℹ️ Автообновление клиента до {latestVersion} отложено: клиент запущен");
                return;
            }

            // Повторная проверка занятости здесь больше не нужна: слот уже наш, ручной
            // клик за время перезагрузки списка получит понятный отказ, а не перехватит
            // операцию.
            await LoadVersionsAsync();

            var match = _availableVersions.FirstOrDefault(v => v.Version == latestVersion);
            if (match == null)
            {
                AddLog($"⚠️ Автообновление: версия {latestVersion} не найдена в свежем списке — пропуск");
                return;
            }

            AddLog($"🤖 Автоматическое обновление клиента до {latestVersion}...");
            await DownloadVersionAsync(match, lease.Token, silent: true);
        }

        private void ShowWindow()
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();

            // Отложенная (при автозапуске в трее) установка компонентов из setup:
            // окно теперь видимо, поэтому UAC-диалоги и прогресс увидит пользователь.
            // Fire-and-forget — не блокируем показ окна; метод сам обрабатывает ошибки.
            if (_pendingSetupComponents)
            {
                _pendingSetupComponents = false;
                _ = ProcessSetupComponentRequestsAsync();
            }

            // Отложенные (при автозапуске в трее) модальные отчёты о крэше/неуспешных
            // установках: окно теперь видимо — показываем их поверх видимого владельца.
            if (_pendingStartupReports)
            {
                _pendingStartupReports = false;
                ShowStartupReports();
            }
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            // Окно закрывает сам Shutdown из ExitApplication — всё уже освобождено.
            if (_exiting) return;

            // Крестик прячет окно в трей только если включена соответствующая настройка
            // и значок в трее действительно есть: без него спрятанное окно вернуть
            // нечем, и лаунчер оставался бы невидимым процессом до перезагрузки.
            if (_minimizeToTray && CanHideToTray)
            {
                e.Cancel = true;
                Hide();
            }
            else
            {
                ExitApplication();
            }
        }

        // Спрятать окно можно, только если его есть чем вернуть — значком в трее.
        // Его нет в режиме проверок интерфейса и когда CreateTrayIcon не удался.
        private bool CanHideToTray => _notifyIcon != null;

        // Выход идёт ровно один раз. Shutdown закрывает главное окно, и его Closing
        // (при выключенном «сворачивать в трей») снова вызывал ExitApplication:
        // повторный UpdateBackgroundService.Dispose дёргал Cancel у уже освобождённого
        // источника отмены — ObjectDisposedException посреди завершения, то есть
        // «падение» с записью launcher_crash_*.txt на каждом штатном выходе.
        private bool _exiting;

        private void ExitApplication()
        {
            if (_exiting) return;
            _exiting = true;
            _watchdog?.Dispose();
            _updateService?.Dispose();
            _notifyIcon?.Dispose();
            try { _clientProcess?.Dispose(); } catch { }
            _clientProcess = null;
            System.Windows.Application.Current.Shutdown();
        }

        // Лаунчер может часами жить в трее (фоновая служба проверяет обновления
        // раз в 3 часа) — без обрезки txtLog рос бы неограниченно на всю сессию.
        private const int MaxLogLines = 1000;

        /// <summary>Сколько строк сейчас в txtLog (меняется только на UI-потоке, в AddLog).</summary>
        private int _logLineCount;

        private void AddLog(string message)
        {
            // В файл пишем ДО Dispatcher.Invoke и вне его: запись на диск на UI-потоке
            // подвешивала бы отрисовку, а строка нужна на диске даже тогда, когда окна
            // нет вовсе (автозапуск в трее, тихое автообновление) — ровно там, где
            // журнал в TextBox никто никогда не увидит.
            Services.LauncherLog.Write(message);

            Dispatcher.Invoke(() =>
            {
                // В окно строка идёт уже на языке интерфейса (в файл выше — как есть, по-русски):
                // так переводится одна новая строка, а не весь накопленный журнал заново.
                string line = $"[{DateTime.Now:HH:mm:ss}] {Tr(message)}\n";
                txtLog.AppendText(line);
                // Строки считаем сами: TextBox.LineCount возвращает −1, пока у поля
                // нет шаблона, а журнал лежит в свёрнутом Expander. Лаунчер, неделями
                // живущий в трее с ни разу не раскрытым журналом, обрезку не проходил
                // вовсе — текст рос без предела.
                foreach (char c in line)
                    if (c == '\n') _logLineCount++;
                if (_logLineCount > MaxLogLines)
                {
                    string text = txtLog.Text;
                    int cut = -1;
                    for (int i = _logLineCount - MaxLogLines; i > 0; i--)
                    {
                        cut = text.IndexOf('\n', cut + 1);
                        if (cut < 0) break;
                    }
                    if (cut >= 0)
                    {
                        txtLog.Text = text.Substring(cut + 1);
                        _logLineCount = MaxLogLines;
                    }
                }
                txtLog.ScrollToEnd();
            });
        }

        // Явное управление индикатором «Ход операции». Раньше стадии определялись по
        // ключевым словам в произвольном тексте лога (AddLog), из-за чего обычные
        // сообщения старта («🔧 Проверка компонентов…», «⚠️ Найдены проблемы…»)
        // ложно зажигали стадии 2-4 без единой реальной загрузки. Теперь стадии
        // выставляются напрямую из конвейера скачивания клиента (DownloadVersionAsync).
        // stage: 0 — сброс (все стадии неактивны), 1..5 — сколько шагов подсвечено
        // (1 Загрузка, 2 +Проверка, 3 +Распаковка, 4 +Установка, 5 Готово).
        private void SetOperationStage(int stage)
        {
            var stages = new[] { stageDownload, stageVerify, stageExtract, stageInstall, stageDone };
            var active = (System.Windows.Media.Brush)FindResource("BrandGreen");
            var pending = (System.Windows.Media.Brush)FindResource("SurfaceRaised");
            var border = (System.Windows.Media.Brush)FindResource("BorderBrush");
            for (int i = 0; i < stages.Length; i++)
            {
                bool lit = i < stage;
                stages[i].Background = lit ? active : pending;
                stages[i].BorderBrush = lit ? active : border;
                stages[i].Opacity = lit ? 1 : 0.72;
            }
            if (stage >= 1 && stage <= stages.Length)
                MotionService.Pulse(stages[Math.Clamp(stage - 1, 0, stages.Length - 1)], 1.12, 180);
            OnBannerStage(stage);
        }

        private void BtnExit_Click(object sender, RoutedEventArgs e)
        {
            ExitApplication();
        }
    }
}
