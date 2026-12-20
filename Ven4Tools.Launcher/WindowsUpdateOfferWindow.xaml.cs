using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Ven4Tools.Launcher.Services;

namespace Ven4Tools.Launcher
{
    /// <summary>
    /// Первый экран сборки «для Windows 10 без обновлений» на необновлённой Windows 10:
    /// обновить Windows (рекомендуем) или сразу поставить клиент без CET. Обновление —
    /// только по кнопке и с отметкой о перезагрузке. Любой сбой (служба отключена, нет
    /// места, не скачалось, не встало, права не выданы) — одна строка с причиной и
    /// переход к клиенту без CET: тупика нет.
    /// </summary>
    public partial class WindowsUpdateOfferWindow : Window
    {
        /// <summary>Чем закончилось окно.</summary>
        internal enum Choice
        {
            /// <summary>Не обновлять — ставить клиент без CET.</summary>
            Skip,
            /// <summary>Обновление не удалось — ставить клиент без CET.</summary>
            Failed,
            /// <summary>Обновление установлено, перезагрузка позже — пока клиент без CET.</summary>
            RestartLater,
            /// <summary>Обновление установлено, компьютер перезагружается.</summary>
            Restarting,
        }

        internal Choice Result { get; private set; } = Choice.Skip;

        /// <summary>Причина сбоя для журнала лаунчера (при <see cref="Choice.Failed"/>).</summary>
        internal string? FailureReason { get; private set; }

        private readonly CancellationTokenSource _cts = new();
        private bool _busy;
        private bool _closed;
        private DispatcherTimer? _autoContinue;

        public WindowsUpdateOfferWindow()
        {
            InitializeComponent();
            var (build, ubr) = WindowsCetSupport.ReadCurrent();
            long mb = WindowsCetUpdate.SizeBytes / 1024 / 1024;

            txtIntro.Text =
                $"Ваша Windows 10 (сборка {build}.{ubr}) давно не получала обновлений. Обычная версия Ven4Tools на ней не запускается: " +
                "в старых сборках Windows есть ошибка, из-за которой падают современные программы на .NET. Её исправляют обновления Windows.";
            txtDetails.Text =
                $"• Ven4Tools скачает одно накопительное обновление Microsoft {WindowsCetUpdate.KbNumber} — {mb} МБ, прямо с сервера Microsoft; файл проверяется по контрольной сумме и подписи Microsoft. Оно заодно закрывает уязвимости Windows.\n" +
                "• Скачивание — от нескольких минут до часа (зависит от интернета), установка — обычно 15–40 минут. Компьютером в это время можно пользоваться.\n" +
                "• Windows попросит права администратора. На диске C: нужно около 10 ГБ свободного места.\n" +
                $"• Потом нужна перезагрузка: Windows несколько минут настраивает обновление, сборка станет {WindowsCetUpdate.ResultBuild}. После перезагрузки Ven4Tools Launcher откроется сам и поставит обычную версию Ven4Tools.";

            Closing += (_, e) =>
            {
                // Закрытие крестиком во время скачивания — отмена обновления, дальше — клиент без CET.
                if (_busy)
                {
                    Result = Choice.Failed;
                    FailureReason = "обновление отменено";
                    _cts.Cancel();
                }
            };
            Closed += (_, _) => _closed = true;
        }

        private void ChkConsent_Changed(object sender, RoutedEventArgs e) =>
            btnUpdate.IsEnabled = chkConsent.IsChecked == true;

        private void BtnSkip_Click(object sender, RoutedEventArgs e)
        {
            Result = Choice.Skip;
            Close();
        }

        private async void BtnUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (chkConsent.IsChecked != true) return;
            _busy = true;
            pnlOffer.Visibility = Visibility.Collapsed;
            pnlProgress.Visibility = Visibility.Visible;
            btnSkip.Visibility = Visibility.Collapsed;
            btnUpdate.Visibility = Visibility.Collapsed;
            txtHeader.Text = "Обновление Windows";

            try
            {
                string? obstacle = WindowsCetUpdate.FindObstacle();
                if (obstacle != null)
                {
                    ShowFailure(obstacle);
                    return;
                }

                txtStage.Text = $"Скачивание обновления {WindowsCetUpdate.KbNumber} с сервера Microsoft...";
                var report = new Progress<(long Done, long Total)>(p =>
                {
                    progress.Value = p.Total == 0 ? 0 : p.Done * 100.0 / p.Total;
                    txtProgress.Text = $"{p.Done / 1024 / 1024} из {p.Total / 1024 / 1024} МБ";
                });
                string path = await Task.Run(() => WindowsCetUpdate.DownloadAndVerifyAsync(report, _cts.Token));

                txtStage.Text = "Установка обновления Windows...";
                txtProgress.Text = "Обычно 15–40 минут. Подтвердите запрос прав администратора. Компьютером можно пользоваться.";
                progress.IsIndeterminate = true;
                var result = await WindowsCetUpdate.InstallAsync(path, _cts.Token);
                progress.IsIndeterminate = false;

                if (result.Outcome != WindowsCetUpdate.Outcome.Installed)
                {
                    ShowFailure(result.Message);
                    return;
                }

                WindowsCetUpdate.ScheduleLauncherAfterReboot();
                _busy = false;
                progress.Value = 100;
                txtHeader.Text = "Обновление установлено";
                txtStage.Text = "Осталось перезагрузить компьютер";
                txtProgress.Text =
                    "После перезагрузки Windows несколько минут настраивает обновление, затем Ven4Tools Launcher откроется сам и поставит обычную версию Ven4Tools. " +
                    "Если перезагрузить позже, сейчас будет установлена версия для этой Windows, а после перезагрузки лаунчер заменит её обычной.";
                btnLater.Visibility = Visibility.Visible;
                btnRestart.Visibility = Visibility.Visible;
            }
            catch (OperationCanceledException)
            {
                ShowFailure("обновление отменено");
            }
            catch (Exception ex)
            {
                ShowFailure(ex.Message);
            }
        }

        // Одна строка с причиной и продолжение без вопросов: через 10 секунд окно само
        // закроется, и лаунчер поставит клиент для этой Windows.
        private void ShowFailure(string reason)
        {
            _busy = false;
            if (_closed) return;
            FailureReason = reason;
            Result = Choice.Failed;
            progress.IsIndeterminate = false;
            progress.Value = 0;
            txtHeader.Text = "Обновить Windows не получилось";
            txtStage.Text = $"Причина: {reason}.";
            txtProgress.Text = "Ничего страшного: Ven4Tools поставит версию, которая работает на этой Windows. Продолжение — через 10 секунд.";
            btnContinue.Visibility = Visibility.Visible;
            _autoContinue = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            _autoContinue.Tick += (_, _) => { _autoContinue.Stop(); Close(); };
            _autoContinue.Start();
        }

        private void BtnContinue_Click(object sender, RoutedEventArgs e)
        {
            _autoContinue?.Stop();
            Close();
        }

        private void BtnLater_Click(object sender, RoutedEventArgs e)
        {
            Result = Choice.RestartLater;
            Close();
        }

        private void BtnRestart_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                WindowsCetUpdate.Restart();
                Result = Choice.Restarting;
            }
            catch (Exception ex)
            {
                // Перезагрузка не запустилась — работаем как «позже».
                LauncherLog.Write($"[Обновление Windows] Перезагрузка не запустилась: {ex.Message}");
                Result = Choice.RestartLater;
            }
            Close();
        }
    }
}
