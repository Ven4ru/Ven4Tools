using System;
using System.IO;
using System.Linq;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Tools;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ven4Tools.ClientUITests
{
    /// <summary>
    /// Оболочка главного окна и каталог карточками.
    ///
    /// Остальные классы набора начинают с каталога (см. <see cref="AppSession.Launch()"/>)
    /// и проверяют разделы. Здесь проверяется сама оболочка: стартовый «Обзор»,
    /// свёрнутые группы меню, шапка с названием раздела, готовые наборы и карточки.
    /// </summary>
    [TestClass]
    public class ModernShellUiTests
    {
        private static readonly string SettingsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ven4Tools");
        private static readonly string ProfilePath = Path.Combine(SettingsDir, "profile.json");

        private static readonly TimeSpan ElementTimeout = TimeSpan.FromSeconds(8);

        private static string? _profileBackup;
        private static bool _profileExisted;
        private static AppSession? _session;
        private static string? _launchError;

        [ClassInitialize]
        public static void ClassInitialize(TestContext context)
        {
            Directory.CreateDirectory(SettingsDir);
            _profileExisted = File.Exists(ProfilePath);
            if (_profileExisted) _profileBackup = File.ReadAllText(ProfilePath);
            File.WriteAllText(ProfilePath,
                "{\"CatalogMode\":\"full\",\"HasSelectedCategory\":true}");

            try { _session = AppSession.LaunchAtOverview(); }
            catch (Exception ex) { _launchError = ex.Message; _session = null; }
        }

        [ClassCleanup]
        public static void ClassCleanup()
        {
            _session?.Dispose();
            _session = null;
            try
            {
                if (_profileExisted && _profileBackup != null) File.WriteAllText(ProfilePath, _profileBackup);
                else if (File.Exists(ProfilePath)) File.Delete(ProfilePath);
            }
            catch { /* восстановление профиля — по возможности */ }
        }

        private static AppSession Require()
        {
            if (_session == null)
            {
                Assert.Inconclusive("Клиент Ven4Tools не запущен, UI-тесты пропущены. Причина: " +
                                    (_launchError ?? "неизвестна"));
            }
            return _session!;
        }

        private static AutomationElement? Find(AppSession s, string automationId) =>
            s.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId(automationId));

        private static AutomationElement? WaitFor(AppSession s, string automationId) =>
            Retry.WhileNull(() => Find(s, automationId), timeout: ElementTimeout,
                interval: TimeSpan.FromMilliseconds(250), throwOnTimeout: false).Result;

        [TestMethod]
        public void ReviewShowsReportAndMarksItRead()
        {
            var s = Require();
            var file = Path.Combine(SettingsDir, "weekly-review.json");
            var old = File.Exists(file) ? File.ReadAllBytes(file) : null;
            WaitFor(s, "btnOverviewTab")!.AsButton().Invoke();
            WaitFor(s, "ReviewButton")!.AsButton().Invoke();
            var window = Retry.WhileNull(() => s.MainWindow.ModalWindows
                .FirstOrDefault(w => w.FindFirstDescendant(cf => cf.ByAutomationId("RunReport")) != null),
                timeout: ElementTimeout, interval: TimeSpan.FromMilliseconds(200)).Result;
            Assert.IsNotNull(window);
            try
            {
                AutomationElement Item(string id) => window!.FindFirstDescendant(cf => cf.ByAutomationId(id))!;
                Item("RunReport").AsButton().Invoke();
                Assert.IsTrue(Retry.WhileFalse(() => Item("Report").Name.Contains("Ошибок за неделю") &&
                    Item("ReadButton").IsEnabled, timeout: TimeSpan.FromSeconds(45)).Result);
                Assert.IsTrue(File.Exists(file));
                Item("ReadButton").AsButton().Invoke();
                Assert.IsTrue(Retry.WhileFalse(() => !Item("ReadButton").IsEnabled, timeout: ElementTimeout).Result);
            }
            finally
            {
                window!.Close();
                if (old == null) File.Delete(file); else File.WriteAllBytes(file, old);
            }
        }

        [TestMethod]
        public void TaskSearchOpensCatalog()
        {
            var s = Require();
            var search = WaitFor(s, "btnTaskSearch");
            Assert.IsNotNull(search);
            search!.AsButton().Invoke();
            var dialog = Retry.WhileNull(() => s.MainWindow.ModalWindows
                .FirstOrDefault(w => w.FindFirstDescendant(cf => cf.ByAutomationId("Query")) != null),
                timeout: ElementTimeout, interval: TimeSpan.FromMilliseconds(250)).Result;
            Assert.IsNotNull(dialog);
            try
            {
                var input = dialog!.FindFirstDescendant(cf => cf.ByAutomationId("Query"));
                Assert.IsNotNull(input);
                input!.AsTextBox().Text = "каталог";
                var item = Retry.WhileNull(() => dialog.FindFirstDescendant(cf => cf.ByAutomationId("Results"))
                    ?.FindFirstDescendant(cf => cf.ByControlType(FlaUI.Core.Definitions.ControlType.Button)),
                    timeout: ElementTimeout, interval: TimeSpan.FromMilliseconds(200)).Result;
                Assert.IsNotNull(item);
                item!.AsButton().Invoke();
                Assert.IsNotNull(WaitFor(s, "btnInstall"));
            }
            finally
            {
                var remaining = s.MainWindow.ModalWindows
                    .FirstOrDefault(w => w.FindFirstDescendant(cf => cf.ByAutomationId("Query")) != null);
                remaining?.Close();
                Find(s, "btnOverviewTab")?.AsButton().Invoke();
            }
        }

        private static bool WaitGone(AppSession s, string automationId) =>
            Retry.WhileTrue(() => Find(s, automationId) is { IsOffscreen: false }, timeout: ElementTimeout,
                interval: TimeSpan.FromMilliseconds(250), throwOnTimeout: false).Success;

        [TestMethod]
        public void Оболочка_Обзор_ГруппыМеню_ШапкаРаздела()
        {
            var s = Require();

            // ── Старт: «Обзор», меню свёрнуто до шести пунктов ──
            Assert.IsNotNull(WaitFor(s, "btnOverviewTab"), "В меню нет пункта «Обзор».");
            Assert.IsNotNull(WaitFor(s, "txtOverviewSummary"), "Клиент должен открываться на «Обзоре».");
            Assert.IsNotNull(Find(s, "btnCatalogTab"), "Пункт «Каталог» должен быть в меню.");
            Assert.IsNull(Find(s, "btnUiModeSwitch"), "Переключателя на прежний интерфейс больше быть не должно.");
            Assert.IsNull(Find(s, "btnDebloaterTab"),
                "«Очистка» должна быть спрятана в группу «Windows», пока группа свёрнута.");
            Assert.IsNull(Find(s, "btnBenchmarkTab"),
                "«Бенчмарк» должен быть спрятан в группу «Сервис», пока группа свёрнута.");

            // ── Группа раскрывается и ведёт в раздел ──
            Find(s, "btnGroupWindows")!.AsButton().Invoke();
            var debloater = WaitFor(s, "btnDebloaterTab");
            Assert.IsNotNull(debloater, "Группа «Windows» не раскрылась.");
            debloater!.AsButton().Invoke();
            Assert.IsTrue(
                Retry.WhileFalse(() => Find(s, "txtHeaderTitle")?.Name == "Очистка", timeout: ElementTimeout,
                    interval: TimeSpan.FromMilliseconds(250), throwOnTimeout: false).Success,
                "В шапке должно стоять название открытого раздела.");

            // ── Быстрое действие «Обзора» ведёт в каталог ──
            Find(s, "btnOverviewTab")!.AsButton().Invoke();
            var toCatalog = WaitFor(s, "btnOverviewCatalog");
            Assert.IsNotNull(toCatalog, "На «Обзоре» нет действия «Собрать набор программ».");
            toCatalog!.AsButton().Invoke();
            Assert.IsNotNull(WaitFor(s, "btnInstall"), "Действие «Обзора» должно открывать каталог.");
        }

        [TestMethod]
        public void ГотовыйНабор_СОбзора_ОтмечаетПрограммыВКаталоге()
        {
            var s = Require();

            Find(s, "btnOverviewTab")!.AsButton().Invoke();
            var home = WaitFor(s, "btnReadySet_home");
            Assert.IsNotNull(home, "На «Обзоре» нет готового набора «Для дома».");
            Assert.IsNotNull(Find(s, "btnReadySet_dev"), "На «Обзоре» нет готового набора «Для разработки».");

            home!.AsButton().Invoke();

            // Набор открывает каталог и отмечает свои программы; установка не начинается.
            try
            {
                var inSet = Retry.WhileNull(() => Find(s, "btnSetRemove_7zip"), timeout: TimeSpan.FromSeconds(40),
                    interval: TimeSpan.FromMilliseconds(400), throwOnTimeout: false).Result;
                Assert.IsNotNull(inSet, "Готовый набор не отметил 7-Zip в каталоге.");
                // Когда поставщик не отдаёт установщик, клиент обязан пропустить недоступную строку.
                // Сверяем с состоянием самой карточки, а не с доступностью внешнего сайта.
                foreach (string id in new[] { "firefox", "telegram", "vlc", "onlyoffice", "sumatra-pdf" })
                {
                    var toggle = WaitFor(s, "chkApp_" + id);
                    Assert.IsNotNull(toggle, $"Нет карточки {id}.");
                    Assert.AreEqual(toggle!.IsEnabled, Find(s, "btnSetRemove_" + id) != null,
                        $"Состав набора не соответствует доступности {id}.");
                }
                Assert.IsNull(Find(s, "btnCancelInstall"), "Готовый набор не должен запускать установку сам.");
            }
            finally
            {
                Find(s, "btnClearSelection")?.AsButton().Invoke();
            }
            Assert.IsTrue(WaitGone(s, "btnSetRemove_7zip"), "«Очистить набор» не сняла отметки.");
            Assert.IsTrue(WaitGone(s, "btnSetRemove_firefox"), "Firefox остался в наборе.");
        }

        /// <summary>Выбирает кнопку-категорию — элемент списка категорий с одиночным выбором.</summary>
        private static void SelectChip(AppSession s, string automationId)
        {
            var chip = Find(s, automationId);
            Assert.IsNotNull(chip, $"Нет кнопки категории {automationId}.");
            chip!.Patterns.SelectionItem.Pattern.Select();
        }

        /// <summary>Отметка на карточке, найденная заново: после перестроения списка старая ссылка не годится.</summary>
        private static bool? IsChecked(AppSession s, string automationId) =>
            Find(s, automationId)?.AsCheckBox().IsChecked;

        /// <summary>Кнопки «в избранное» на карточках — у них нет своего AutomationId, ищутся по значку.</summary>
        private static int FavoriteButtons(AppSession s) =>
            s.MainWindow.FindAllDescendants(cf => cf.ByControlType(FlaUI.Core.Definitions.ControlType.Button))
                .Count(b => b.Name == "☆" || b.Name == "★");

        private static void WaitFavorites(AppSession s) =>
            Retry.WhileTrue(() => FavoriteButtons(s) == 0, timeout: ElementTimeout,
                interval: TimeSpan.FromMilliseconds(250), throwOnTimeout: false);

        // Главный список карточек — обычный ItemsControl с группами (см. FlatItemsControl.cs).
        // У кнопок внутри обычного ItemsControl после ухода с вкладки и возврата пропадали узлы
        // автоматизации; проверяется, что со списком карточек этого не происходит.
        [TestMethod]
        public void НовыйКаталог_КнопкиКарточек_ПослеВозвратаНаВкладку()
        {
            var s = Require();

            UiNav.Find(s, "btnCatalogTab")!.AsButton().Invoke();
            Assert.IsNotNull(Retry.WhileNull(() => Find(s, "chkApp_7zip"), timeout: TimeSpan.FromSeconds(40),
                interval: TimeSpan.FromMilliseconds(400), throwOnTimeout: false).Result, "Каталог не загрузился.");
            WaitFavorites(s);
            var before = FavoriteButtons(s);
            Assert.IsTrue(before > 0, "На карточках не нашлось кнопок «в избранное».");

            for (var round = 1; round <= 2; round++)
            {
                UiNav.Find(s, "btnOverviewTab")!.AsButton().Invoke();
                Assert.IsTrue(WaitGone(s, "chkApp_7zip"), "Уход с вкладки каталога не сработал.");
                UiNav.Find(s, "btnCatalogTab")!.AsButton().Invoke();
                Assert.IsNotNull(WaitFor(s, "chkApp_7zip"), $"Возврат {round}: отметки карточек пропали из дерева автоматизации.");
                WaitFavorites(s);
                var after = FavoriteButtons(s);
                Assert.IsTrue(after > 0, $"Возврат {round}: кнопки карточек пропали из дерева автоматизации (было {before}).");
            }
        }

        [TestMethod]
        public void НовыйКаталог_Карточки_ВашНабор_Категории()
        {
            var s = Require();

            UiNav.Find(s, "btnCatalogTab")!.AsButton().Invoke();
            Assert.IsNotNull(WaitFor(s, "chipCategory_all"), "В каталоге нет кнопок-категорий.");

            var card = Retry.WhileNull(() => Find(s, "chkApp_7zip"), timeout: TimeSpan.FromSeconds(40),
                interval: TimeSpan.FromMilliseconds(400), throwOnTimeout: false).Result;
            Assert.IsNotNull(card, "Карточка 7-Zip не появилась — каталог не загрузился.");

            // ── Отметка на карточке попадает в «Ваш набор» ──
            Assert.IsNull(Find(s, "btnSetRemove_7zip"), "До отметки программы в наборе быть не должно.");
            card!.AsCheckBox().IsChecked = true;
            Assert.IsNotNull(WaitFor(s, "btnSetRemove_7zip"), "Отмеченная программа не появилась в панели «Ваш набор».");
            Assert.AreEqual("Выбрано приложений: 1", Find(s, "txtSelectionBar")?.Name);
            Assert.IsTrue(Find(s, "btnInstall")!.IsEnabled, "С программой в наборе кнопка установки должна быть доступна.");

            var code = WaitFor(s, "txtSetCode");
            Assert.IsNotNull(code, "У непустого набора должен показываться его код.");
            Assert.AreEqual("V4T:7zip", code!.AsTextBox().Text);

            // ── Категория прячет чужие карточки, но набор не трогает ──
            SelectChip(s, "chipCategory_Браузеры");
            Assert.IsTrue(WaitGone(s, "chkApp_7zip"), "В категории «Браузеры» карточки 7-Zip быть не должно.");
            Assert.IsNotNull(Find(s, "chkApp_firefox"), "В категории «Браузеры» должен остаться Firefox.");
            Assert.IsNotNull(Find(s, "btnSetRemove_7zip"), "Смена категории не должна выбрасывать программу из набора.");

            SelectChip(s, "chipCategory_all");
            Assert.IsNotNull(WaitFor(s, "chkApp_7zip"), "«Все» должна возвращать полный каталог.");
            Assert.AreEqual(true, IsChecked(s, "chkApp_7zip"), "Отметка должна пережить смену категории.");

            // ── Редкие действия свёрнуты ──
            Assert.IsNull(Find(s, "btnRefreshCatalog"), "Инструменты каталога должны быть свёрнуты.");
            Assert.IsNotNull(UiNav.FindCatalogTool(s, "btnRefreshCatalog"), "Инструменты каталога не раскрылись.");

            // ── Уход с вкладки и возврат: набор на месте ──
            UiNav.Find(s, "btnOverviewTab")!.AsButton().Invoke();
            Assert.IsTrue(WaitGone(s, "chipCategory_all"), "Уход с вкладки каталога не сработал.");
            UiNav.Find(s, "btnCatalogTab")!.AsButton().Invoke();
            Assert.IsNotNull(WaitFor(s, "btnSetRemove_7zip"), "После возврата на вкладку набор должен быть на месте.");
            Assert.AreEqual(true, IsChecked(s, "chkApp_7zip"), "Отметка должна пережить уход с вкладки.");
            // Категории обязаны остаться в дереве автоматизации и после ухода с вкладки:
            // раньше после возврата они были видны на экране, но не программам чтения с экрана.
            Assert.IsNotNull(Find(s, "chipCategory_all"), "После возврата на вкладку категории пропали из дерева автоматизации.");

            // ── Крестик в наборе снимает отметку с карточки ──
            Find(s, "btnSetRemove_7zip")!.AsButton().Invoke();
            Assert.IsTrue(WaitGone(s, "btnSetRemove_7zip"), "Программа не убралась из набора.");
            Assert.AreEqual(false, IsChecked(s, "chkApp_7zip"), "Крестик в наборе должен снимать отметку с карточки.");
            Assert.AreEqual("Выбрано приложений: 0", Find(s, "txtSelectionBar")?.Name);
        }
    }
}
