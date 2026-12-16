using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Ven4Tools.Launcher.Models;
using Ven4Tools.Launcher.Services;
using Ven4Tools.Shared;

namespace Ven4Tools.Launcher
{
    public partial class MainWindow
    {
        // Что было известно о подписанном version.json CDN при последней загрузке
        // списка версий — только чтобы объяснить отсутствие хеша у версии (см.
        // ClientHashAvailability), а не как источник доверия.
        private bool _cdnManifestLoaded;
        private string? _cdnClientVersion;

        // Последний подписанный манифест CDN, полученный в этом сеансе, — ради списка
        // отозванных версий: отозванную версию из списка не качаем вовсе (иначе отказ
        // пришёл бы только после загрузки, и то лишь на пути без хеша CDN). CDN не
        // ответил при очередной загрузке списка — остаётся прежний.
        private CdnVersionInfo? _cdnRevocationInfo;

        private async Task LoadVersionsAsync()
        {
            try
            {
                // CDN — основной источник ссылки на текущую версию (быстрее GitHub).
                // Список всех версий по-прежнему берём из GitHub-релизов; для версии,
                // совпадающей с CDN, основной ссылкой ставим CDN, а GitHub — резервом.
                // Если релизы GitHub списка не дали — запись о текущей версии строится
                // из одного подписанного манифеста CDN (см. TryUseCdnAsVersionList).
                CdnVersionInfo? cdnInfo = null;
                try
                {
                    // Причину отказа пишем в журнал: «CDN недоступен» одинаково
                    // покрывало и сеть, и отклонённую подпись, и из-за этого реальный
                    // дефект (BOM в манифесте ломал проверку ECDSA) выглядел как
                    // недоступность сервера.
                    string? cdnFailure = null;
                    using var cdnService = new CdnService(reason => cdnFailure = reason);
                    _cdnManifestLoaded = false;
                    _cdnClientVersion = null;
                    cdnInfo = await cdnService.GetVersionInfoAsync();
                    _cdnManifestLoaded = cdnInfo != null;
                    _cdnClientVersion = cdnInfo?.Client?.Version;
                    if (cdnInfo != null)
                    {
                        _cdnRevocationInfo = cdnInfo;
                        string? installedVersion = ReadInstalledClientVersion();
                        if (ClientRevocation.IsVersionRevoked(cdnInfo, installedVersion))
                            AddLog($"⚠️ Установленная версия клиента {VersionComparer.ToDisplay(installedVersion)} отозвана — обновите клиент");
                    }
                    if (cdnInfo?.Client?.ZipUrl != null)
                        AddLog($"🌐 CDN доступен: клиент {cdnInfo.Client.Version}");
                    else
                    {
                        AddLog(LauncherEdition.UsesGitHubReleases
                            ? "⚠️ CDN недоступен, использую GitHub как основной источник"
                            : "⚠️ Манифест CDN недоступен — список версий клиента не получен");
                        if (!string.IsNullOrEmpty(cdnFailure))
                            AddLog($"   ↳ {cdnFailure}");
                    }

                    // Свежий подписанный cdn_ip сохраняем для IP-pinning на будущее
                    // (следующий запуск при блокировке домена по DNS пойдёт по этому IP).
                    string? freshIp = CdnService.LastKnownCdnIp;
                    if (!string.IsNullOrEmpty(freshIp) && freshIp != _lastKnownCdnIp)
                    {
                        _lastKnownCdnIp = freshIp;
                        SaveSettings();
                    }
                }
                catch { AddLog("⚠️ CDN недоступен, использую GitHub как основной источник"); }

                // Сборка для Windows 10 без обновлений: версии клиента — только из её
                // подписанного манифеста. В релизах GitHub обычный клиент с CET, который
                // на такой Windows падает при запуске.
                if (!LauncherEdition.UsesGitHubReleases)
                {
                    if (!TryUseCdnAsVersionList(cdnInfo, "сборка для Windows 10 без обновлений"))
                    {
                        UpdateVersionDisplay(null);
                        CheckExistingClient();
                    }
                    return;
                }

                AddLog("🔍 Загрузка списка версий с GitHub...");
                var gitHubService = new GitHubService();

                var (releases, error) = await gitHubService.GetAllReleasesWithError();

                if (error != null)
                {
                    AddLog($"❌ {error}");
                    // Список релизов не получен (GitHub недоступен, rate-limit 403 и
                    // т.п.), но подписанный version.json CDN описывает текущую версию
                    // клиента полностью — установка и обновление идут по нему.
                    if (TryUseCdnAsVersionList(cdnInfo, "GitHub недоступен"))
                        return;
                    // Нет ни GitHub, ни CDN (офлайн). Уже установленный на диске клиент
                    // должен оставаться запускаемым: отражаем его в панели версии и в
                    // состоянии кнопки независимо от сети.
                    CheckExistingClient();
                    return;
                }

                AddLog($"📦 Найдено релизов: {releases.Count}");

                _availableVersions = new System.Collections.Generic.List<ClientVersionInfo>();
                // «latest» — первый стабильный релиз именно с клиентским zip-архивом;
                // launcher-only релизы (без Client-*.zip) не должны помечаться как latest.
                // Предикат/маппинг общие с автообновлением — см. ClientVersionMapper.
                var firstStable = ClientVersionMapper.FindFirstStableClientRelease(releases);
                foreach (var release in releases)
                {
                    var version = release.tag_name?.TrimStart('v');
                    if (string.IsNullOrEmpty(version)) continue;

                    var clientAsset = ClientVersionMapper.FindClientZipAsset(release);
                    if (clientAsset != null)
                    {
                        // Качаем только с доверенных доменов GitHub по HTTPS
                        if (!DownloadValidator.IsAllowedDownloadHost(clientAsset.browser_download_url))
                        {
                            AddLog($"   ⛔ {version} — недоверенный хост загрузки, релиз пропущен: {clientAsset.browser_download_url}");
                            continue;
                        }

                        // Базовый маппинг (GitHub-ссылка) — общий с автообновлением;
                        // CDN-подстановку накладываем поверх только в этом ручном пути.
                        var info = ClientVersionMapper.MapRelease(release, firstStable)!;
                        string githubUrl = clientAsset.browser_download_url ?? "";
                        // GitHub-ссылка есть всегда — крайний резерв в цепочке источников.
                        info.GithubUrl = githubUrl;

                        // Если CDN знает эту версию — качаем с CDN (быстрее),
                        // остальные источники (прямой IP, зеркало, GitHub) остаются
                        // резервом в цепочке кандидатов (см. DownloadVersionAsync).
                        // Какие поля манифеста куда ложатся — в одном месте,
                        // ClientVersionMapper.ApplyCdnClientInfo.
                        if (ClientVersionMapper.ApplyCdnClientInfo(info, cdnInfo?.Client))
                            AddLog($"   ⚡ {version} → CDN (резерв: прямой IP, хостинг, GitHub)");

                        AddLog($"   ✅ {version}{(release.prerelease ? " [PRE]" : "")} → {clientAsset.name}");
                        _availableVersions.Add(info);
                    }
                    else
                    {
                        var assetNames = release.assets != null
                            ? string.Join(", ", release.assets.Select(a => a.name))
                            : "нет";
                        AddLog($"   ⚠️ {version} — нет подходящего .zip (assets: {assetNames})");
                    }
                }

                _availableVersions.Sort((a, b) => VersionComparer.Compare(b.Version, a.Version));

                if (_availableVersions.Any())
                {
                    UpdateVersionDisplay(_availableVersions.FirstOrDefault(v => v.IsLatest));
                    AddLog($"✅ Загружено {_availableVersions.Count} версий");
                    CheckExistingClient();
                    CheckClientUpdateAvailable();
                }
                else
                {
                    AddLog("⚠️ Нет релизов с подходящим .zip-активом (см. детали выше)");
                    // GitHub ответил, но ни одного пригодного архива клиента в его
                    // релизах нет — тот же запасной путь, что и при недоступном GitHub.
                    if (!TryUseCdnAsVersionList(cdnInfo, "в релизах GitHub нет архива клиента"))
                        UpdateVersionDisplay(null);
                }
            }
            catch (Exception ex)
            {
                AddLog($"❌ Ошибка загрузки версий: {ex.Message}");
            }
        }

        // Запасной источник списка версий: подписанный version.json CDN. Применяется,
        // только когда релизы GitHub список не дали. Запись строится тем же типом и
        // тем же кодом, что и подстановка CDN поверх релиза (ClientVersionMapper), и
        // дальше идёт обычным путём — установка, обновление, дельта, «Проверить и
        // восстановить». Проверки не ослабляются: cdnInfo бывает только с
        // подтверждённой подписью (CdnService), запись без SHA256 из него не строится,
        // а загрузчик сверяет с этим хешем каждый источник.
        //
        // Защита от понижения версии остаётся прежней: обновление предлагается, только
        // если версия из манифеста новее установленной (CheckClientUpdateAvailable), а
        // DownloadVersionAsync отказывается ставить версию старее той, что на диске, —
        // подписанный, но устаревший манифест клиента не откатит.
        //
        // Возвращает false, если пригодной записи в манифесте нет — список версий
        // остаётся как был.
        private bool TryUseCdnAsVersionList(CdnVersionInfo? cdnInfo, string why)
        {
            var current = ClientVersionMapper.BuildFromCdnManifest(cdnInfo);
            if (current == null)
            {
                if (cdnInfo != null)
                    AddLog("⚠️ В подписанном манифесте CDN нет пригодных сведений о клиенте (версия, ссылка, SHA256) — список версий недоступен");
                return false;
            }

            _availableVersions = new System.Collections.Generic.List<ClientVersionInfo> { current };
            AddLog($"🌐 Список версий взят с CDN ({why}): клиент {current.Version} из подписанного version.json");
            AddLog("   ↳ Описание и дата релиза недоступны — их даёт только GitHub");

            UpdateVersionDisplay(current.IsLatest ? current : null);
            CheckExistingClient();
            CheckClientUpdateAvailable();
            return true;
        }

        // Три состояния кнопки запуска/загрузки клиента с фиксированными текстом и
        // цветом — единый источник вместо повторяющихся хардкод-RGB в четырёх местах.
        private enum LaunchButtonState { Launch, Download, Update }

        // Зелёный — фирменный цвет действия «вперёд», янтарный оставлен обновлению.
        private static readonly System.Windows.Media.Brush UpdateBrush   = CreateFrozenBrush(251, 191, 36);  // янтарный

        private static System.Windows.Media.Brush CreateFrozenBrush(byte r, byte g, byte b)
        {
            var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
            brush.Freeze(); // общая иммутабельная кисть, безопасна для повторного использования
            return brush;
        }

        private void SetLaunchButtonState(LaunchButtonState state)
        {
            btnRunCurrent.Visibility = state == LaunchButtonState.Update ? Visibility.Visible : Visibility.Collapsed;
            quickPages.Visibility = state == LaunchButtonState.Download ? Visibility.Collapsed : Visibility.Visible;
            btnLaunchApp.Content = state switch
            {
                LaunchButtonState.Launch   => "🚀 Запустить Ven4Tools",
                LaunchButtonState.Download => "📥 Загрузить Ven4Tools",
                LaunchButtonState.Update   => "⬆ Обновить Ven4Tools",
                _                          => btnLaunchApp.Content
            };
            btnLaunchApp.Background = state == LaunchButtonState.Update
                ? UpdateBrush
                : (System.Windows.Media.Brush)FindResource("BrandGreen");

            // Заголовок карточки говорит, что с клиентом сейчас, — рядом стоит кнопка,
            // которая на это отвечает.
            txtHeroTitle.Text = state switch
            {
                LaunchButtonState.Launch   => "Клиент установлен",
                LaunchButtonState.Download => "Клиент не установлен",
                LaunchButtonState.Update   => "Доступно обновление клиента",
                _                          => "Готов к установке"
            };
        }

        // quiet=true — вызов на этапе инициализации окна: состояние кнопки и панель
        // версии выставляются синхронно (без ожидания сети), но без записи в журнал,
        // чтобы не дублировать строку при последующем вызове из LoadVersionsAsync.
        private void CheckExistingClient(bool quiet = false)
        {
            string clientExe = Path.Combine(_clientPath, LauncherPaths.ClientExeName);
            if (File.Exists(clientExe))
            {
                var versionInfo    = FileVersionInfo.GetVersionInfo(clientExe);
                string currentVersion = VersionComparer.ToDisplay(versionInfo.FileVersion ?? "unknown");
                txtInstalledVersion.Text = $"Текущая версия: {currentVersion}";
                SetLaunchButtonState(LaunchButtonState.Launch);
                if (!_isUiTestMode)
                    LauncherLanguage.PrefetchClientPack(currentVersion);
                if (!quiet)
                    AddLog($"✅ Найден клиент версии {currentVersion}");
            }
            else
            {
                txtInstalledVersion.Text = "Текущая версия: не установлена";
                SetLaunchButtonState(LaunchButtonState.Download);
            }
        }

        // Сравнивает установленную версию клиента с последней доступной и переключает
        // btnLaunchApp в состояние «Обновить», если найдена более новая версия.
        // Вызывается после LoadVersionsAsync — общий путь и для ручной проверки
        // («Проверить обновления»), и для авто-обновления (Task 6).
        private void CheckClientUpdateAvailable()
        {
            string clientExe = Path.Combine(_clientPath, LauncherPaths.ClientExeName);
            if (!File.Exists(clientExe)) { _clientUpdateAvailable = false; return; }

            string installedVersion = FileVersionInfo.GetVersionInfo(clientExe).FileVersion ?? "0.0.0";
            var latest = _availableVersions.FirstOrDefault(v => v.IsLatest);

            // Сборка для Windows 10 без обновлений: клиент на диске может быть не того
            // канала, что нужен этой Windows. Обычный клиент (с CET) на необновлённой
            // Windows падает при запуске; клиент без CET после обновления Windows работает,
            // но без защиты теневого стека. Та же версия нужного канала — это обновление.
            if (LauncherEdition.IsWin10Legacy && latest != null &&
                !VersionComparer.IsNewer(installedVersion, latest.Version))
            {
                bool wantLegacy = LauncherEdition.ClientUsesLegacyBuild;
                if (PeCetCompat.IsCetCompatFile(clientExe) == wantLegacy)
                {
                    _clientUpdateAvailable = true;
                    _autoInstallClientAfterVersions = true;
                    UpdateVersionDisplay(latest);
                    SetLaunchButtonState(LaunchButtonState.Update);
                    AddLog(wantLegacy
                        ? $"📢 Установлен клиент для обновлённой Windows — заменю его версией {latest.Version} для Windows 10 без обновлений"
                        : $"📢 Windows обновлена — заменю клиент обычной версией {latest.Version} с защитой CET");
                    return;
                }
            }

            if (latest == null || !VersionComparer.IsNewer(latest.Version, installedVersion))
            {
                _clientUpdateAvailable = false;
                return;
            }

            _clientUpdateAvailable  = true;
            UpdateVersionDisplay(latest);
            SetLaunchButtonState(LaunchButtonState.Update);
            AddLog($"📢 Доступно обновление клиента: {VersionComparer.ToDisplay(installedVersion)} → {latest.Version}");
        }

        // Единственная доступная (актуальная) версия клиента — старые релизы больше
        // не выбираются вручную (у них нет zip-ассета, см. prune-old-client-assets.yml):
        // версия и дата релиза показываются как статичная информация, а не как выбор
        // из списка. Не путать с txtInstalledVersion (CheckExistingClient) — это то,
        // что реально стоит на диске у пользователя, а не то, что доступно на сервере.
        private void UpdateVersionDisplay(ClientVersionInfo? version)
        {
            _selectedVersion = version;

            if (version == null)
            {
                txtClientVersion.Text = "Актуальная версия: —";
                txtVersionInfo.Text   = "Нет доступной версии";
                return;
            }

            txtClientVersion.Text = $"Актуальная версия: {version.Version}";
            txtVersionInfo.Text = version.FileSize > 0
                ? $"Релиз от {version.ReleaseDate:dd.MM.yyyy}  ·  {version.FileSize / 1024 / 1024} МБ"
                : version.ReleaseDate != default
                    ? $"Релиз от {version.ReleaseDate:dd.MM.yyyy}"
                    : "Информация о релизе недоступна";

            if (_detailsPanelOpen)
                ShowReleaseNotes(version.ReleaseNotes);
        }

        private void ShowReleaseNotes(string? notes)
        {
            fdvReleaseNotes.Document = ParseMarkdown(ReleaseNotesText.ForLanguage(notes, LauncherLanguage.Current));
        }

        private void BtnChangelog_Click(object sender, RoutedEventArgs e)
        {
            _detailsPanelOpen = !_detailsPanelOpen;
            if (_detailsPanelOpen)
            {
                colDetails.Width = new System.Windows.GridLength(300);
                MotionService.SlideIn(fdvReleaseNotes, 12, 200);
                if (_selectedVersion != null)
                    ShowReleaseNotes(_selectedVersion.ReleaseNotes);
            }
            else
            {
                colDetails.Width = new System.Windows.GridLength(0);
            }
        }

        private void BtnCloseDetails_Click(object sender, RoutedEventArgs e)
        {
            _detailsPanelOpen = false;
            colDetails.Width  = new System.Windows.GridLength(0);
        }

        private System.Windows.Documents.FlowDocument ParseMarkdown(string? markdown)
        {
            var doc = new System.Windows.Documents.FlowDocument
            {
                Background  = System.Windows.Media.Brushes.Transparent,
                Foreground  = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.White),
                FontFamily  = new System.Windows.Media.FontFamily("Segoe UI"),
                FontSize    = 12,
                PagePadding = new Thickness(4)
            };

            if (string.IsNullOrWhiteSpace(markdown))
            {
                doc.Blocks.Add(new System.Windows.Documents.Paragraph(
                    new System.Windows.Documents.Run("Нет описания для этой версии.")
                    { Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(170, 170, 170)) }));
                return doc;
            }

            var accentBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0, 120, 212));
            var subBrush    = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(150, 200, 255));
            var textBrush   = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.White);
            var mutedBrush  = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(170, 170, 170));

            System.Windows.Documents.List? currentList = null;

            foreach (var rawLine in markdown.Split('\n'))
            {
                string line = rawLine.TrimEnd('\r');

                if (line.StartsWith("## "))
                {
                    currentList = null;
                    var para = new System.Windows.Documents.Paragraph
                    {
                        Margin          = new Thickness(0, 8, 0, 2),
                        BorderBrush     = accentBrush,
                        BorderThickness = new Thickness(0, 0, 0, 1),
                        Padding         = new Thickness(0, 0, 0, 2)
                    };
                    para.Inlines.Add(new System.Windows.Documents.Run(line.Substring(3))
                        { FontWeight = FontWeights.Bold, FontSize = 14, Foreground = accentBrush });
                    doc.Blocks.Add(para);
                }
                else if (line.StartsWith("### "))
                {
                    currentList = null;
                    var para = new System.Windows.Documents.Paragraph { Margin = new Thickness(0, 6, 0, 2) };
                    para.Inlines.Add(new System.Windows.Documents.Run(line.Substring(4))
                        { FontWeight = FontWeights.SemiBold, FontSize = 12, Foreground = subBrush });
                    doc.Blocks.Add(para);
                }
                else if (line.StartsWith("- ") || line.StartsWith("* "))
                {
                    if (currentList == null)
                    {
                        currentList = new System.Windows.Documents.List
                        {
                            MarkerStyle = System.Windows.TextMarkerStyle.Disc,
                            Margin      = new Thickness(16, 2, 0, 2),
                            Padding     = new Thickness(8, 0, 0, 0)
                        };
                        doc.Blocks.Add(currentList);
                    }
                    var item = new System.Windows.Documents.ListItem();
                    var ip   = new System.Windows.Documents.Paragraph { Margin = new Thickness(0) };
                    ip.Inlines.Add(new System.Windows.Documents.Run(line.Substring(2).Trim()) { Foreground = textBrush });
                    item.Blocks.Add(ip);
                    currentList.ListItems.Add(item);
                }
                else if (string.IsNullOrWhiteSpace(line))
                {
                    currentList = null;
                }
                else
                {
                    currentList = null;
                    var para = new System.Windows.Documents.Paragraph { Margin = new Thickness(0, 2, 0, 2) };
                    para.Inlines.Add(new System.Windows.Documents.Run(line) { Foreground = mutedBrush });
                    doc.Blocks.Add(para);
                }
            }

            return doc;
        }
    }
}
