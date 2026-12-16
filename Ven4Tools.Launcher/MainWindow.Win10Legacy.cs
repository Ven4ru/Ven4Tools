using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Ven4Tools.Launcher.Services;

namespace Ven4Tools.Launcher
{
    /// <summary>
    /// Стартовый шаг сборки «для Windows 10 без обновлений» (LauncherEdition). В обычной
    /// сборке не делает ничего.
    ///
    /// Цель — у человека со старой Windows 10 Ven4Tools в итоге работает всегда:
    ///   * Windows в порядке — обычный клиент, как у обычного лаунчера;
    ///   * Windows без нужного обновления — первым экраном предложение обновить Windows
    ///     (WindowsUpdateOfferWindow); «Не обновлять», сбой обновления или «перезагрузить
    ///     позже» — сразу ставится клиент без CET, без вопросов;
    ///   * после перезагрузки (лаунчер запускается сам, ключ --after-windows-update) —
    ///     проверка сборки и установка обычного клиента, а если обновление не
    ///     применилось — клиента без CET.
    /// Канал клиента определяется сборкой Windows при каждой проверке версий, поэтому и
    /// без этого шага лаунчер переводит клиента на обычную версию, когда Windows
    /// обновили другим путём (CheckClientUpdateAvailable).
    /// </summary>
    public partial class MainWindow
    {
        // Поставить или заменить клиент сразу после загрузки списка версий. Ставится и
        // проверкой версий, если клиент на диске не того канала, что нужен этой Windows
        // (CheckClientUpdateAvailable): замена идёт без вопросов — обычный клиент на старой
        // Windows не запускается вовсе, а клиент без CET на обновлённой лишён защиты.
        private bool _autoInstallClientAfterVersions;

        /// <returns>true — компьютер перезагружается, лаунчер нужно закрыть.</returns>
        private bool RunWin10LegacyStartup(bool startHidden)
        {
            if (!LauncherEdition.IsWin10Legacy) return false;

            var (build, ubr) = WindowsCetSupport.ReadCurrent();
            bool needsWorkaround = WindowsCetSupport.NeedsWorkaround(build, ubr);

            // Продолжение после перезагрузки. Решает отметка «обновление ждёт перезагрузки» и
            // время загрузки системы, а не ключ запуска: запись автозапуска может сработать и
            // до перезагрузки (Explorer перезапустился), и тогда лаунчер просто работает дальше.
            // Ключ без отметки — запись осталась от прошлого раза: она снимается так же.
            bool afterUpdateSwitch = Environment.GetCommandLineArgs().Any(a =>
                string.Equals(a, WindowsCetUpdate.AfterUpdateSwitch, StringComparison.OrdinalIgnoreCase));
            bool pending = WindowsCetUpdate.RebootPending;
            if ((pending && (WindowsCetUpdate.RebootedSincePending || !needsWorkaround)) ||
                (afterUpdateSwitch && !pending))
            {
                WindowsCetUpdate.ClearPending();
                AddLog(needsWorkaround
                    ? $"⚠️ Обновление Windows не применилось (сборка {build}.{ubr}) — ставлю Ven4Tools для этой Windows"
                    : $"✅ Windows обновлена (сборка {build}.{ubr}) — ставлю обычную версию Ven4Tools");
                _autoInstallClientAfterVersions = true;
                return false;
            }

            if (!needsWorkaround) return false;
            if (pending)
            {
                AddLog("ℹ️ Обновление Windows установлено и ждёт перезагрузки — после неё Ven4Tools перейдёт на обычную версию");
                return false;
            }

            AddLog($"ℹ️ Windows 10 без обновлений (сборка {build}.{ubr}) — Ven4Tools будет в версии для этой Windows");
            if (WindowsCetUpdate.OfferAlreadyAnswered || startHidden) return false;

            var offer = new WindowsUpdateOfferWindow { Owner = this };
            offer.ShowDialog();
            switch (offer.Result)
            {
                case WindowsUpdateOfferWindow.Choice.Restarting:
                    WindowsCetUpdate.RememberOfferAnswer("installed");
                    AddLog("🔄 Обновление Windows установлено — компьютер перезагружается");
                    return true;
                case WindowsUpdateOfferWindow.Choice.RestartLater:
                    WindowsCetUpdate.RememberOfferAnswer("installed");
                    AddLog("✅ Обновление Windows установлено, перезагрузка позже — пока ставлю Ven4Tools для этой Windows");
                    break;
                case WindowsUpdateOfferWindow.Choice.Failed:
                    WindowsCetUpdate.RememberOfferAnswer("failed");
                    AddLog($"⚠️ Обновить Windows не получилось: {offer.FailureReason} — ставлю Ven4Tools для этой Windows");
                    break;
                default:
                    WindowsCetUpdate.RememberOfferAnswer("skip");
                    AddLog("ℹ️ Обновление Windows пропущено — ставлю Ven4Tools для этой Windows");
                    break;
            }
            _autoInstallClientAfterVersions = true;
            return false;
        }

        // Установка клиента нужного канала без нажатия кнопки: клиента нет — ставим,
        // стоит клиент не того канала (или старее) — заменяем.
        private async Task AutoInstallClientAsync()
        {
            _autoInstallClientAfterVersions = false;
            bool installed = File.Exists(Path.Combine(_clientPath, LauncherPaths.ClientExeName));
            if (installed && !_clientUpdateAvailable) return;

            var target = _availableVersions.FirstOrDefault(v => v.IsLatest);
            if (target == null)
            {
                AddLog("❌ Нет доступных версий — установите клиент кнопкой, когда появится интернет");
                return;
            }
            if (!installed && !ConfirmSmartAppControlBeforeInstall()) return;

            using var lease = TryBeginOperation("Установка клиента", TimeSpan.FromMinutes(30));
            if (lease == null) return;
            _selectedVersion = target;
            AddLog($"📥 Установка клиента {target.Version}...");
            await DownloadVersionAsync(target, lease.Token);
        }
    }
}
