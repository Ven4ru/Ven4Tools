using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Ven4Tools.Launcher.Models;
using Ven4Tools.Launcher.Services;

namespace Ven4Tools.Launcher
{
    public partial class MainWindow
    {
        private async void BtnDeleteClient_Click(object sender, RoutedEventArgs e)
        {
            if (_isUiTestMode)
            {
                AddLog("UI test: удаление клиента");
                return;
            }

            var answer = MessageBox.Show(
                "Будет удалено:\n" +
                $"• Папка клиента: {_clientPath}\n" +
                "• Ярлыки на рабочем столе\n" +
                "• Ярлыки в меню Пуск\n" +
                "• Запись автозапуска в реестре\n\n" +
                "Оформление Windows из «Персонализации» (тема панели задач, ушки, «Свой Пуск», курсоры, обои, звуки) вернётся, каким было до Ven4Tools.\n\n" +
                "Настройки и логи лаунчера сохраняются.\n\n" +
                "Продолжить?",
                "Удаление клиента Ven4Tools",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (answer != MessageBoxResult.Yes) return;

            if (!InstallPathGuard.IsClientPathSafe(_clientPath, _dataFolderPath))
            {
                AddLog($"⛔ Удаление отменено: папка клиента указывает на защищённую папку ({_clientPath})");
                MessageBox.Show(
                    $"Папка клиента:\n{_clientPath}\n\n" +
                    "совпадает с защищённой пользовательской папкой (Downloads/Документы/Рабочий стол " +
                    "и т.п.) целиком. Удаление отменено во избежание потери данных.",
                    "Небезопасный путь установки", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            // Удаление — такая же операция над папкой клиента, как установка: без
            // слота оно шло параллельно с загрузкой или тихим автообновлением и
            // сносило каталог, в который те как раз переносили файлы.
            using var lease = TryBeginOperation("Удаление клиента", Timeout.InfiniteTimeSpan);
            if (lease == null) return;
            MarkClientFolderChanged();

            // Файлы запущенного клиента залочены: Directory.Delete удалил бы всё
            // незанятое и упал на exe/dll — на диске остался бы полуразобранный клиент.
            if (IsClientRunning())
            {
                AddLog("⏸ Удаление отменено: клиент запущен");
                MessageBox.Show(
                    "Ven4Tools сейчас запущен.\n\nЗакройте клиент и повторите удаление.",
                    "Клиент запущен", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            btnDeleteClient.IsEnabled = false;
            AddLog("🗑️ Удаление клиента...");

            try
            {
                await Task.Run(() =>
                {
                    // Сначала — вернуть «Персонализацию» (тема панели, ушки, «Свой Пуск», курсоры,
                    // обои, автозапуски): откатывает её только клиент, после удаления будет нечем.
                    int revert = PersonalizationRevertRunner.RunFor(_clientPath);
                    AddLog(revert switch
                    {
                        0 => "   ↩ Персонализация возвращена, как было до Ven4Tools",
                        2 => "   ℹ️ Персонализация: клиент не найден — откатывать нечем",
                        5 => "   ℹ️ Персонализация: клиент старой версии не умеет откатывать — обновите клиент, чтобы вернуть оформление",
                        3 => "   ⚠️ Персонализация не возвращена: откат отменён или не запустился",
                        _ => "   ⚠️ Персонализация вернулась не полностью — подробности в журнале клиента",
                    });

                    if (Directory.Exists(_clientPath))
                    {
                        // Если рядом с клиентом лежит что-то ещё (папку привязали через
                        // «Найти клиент на диске»), удаляем только файлы клиента, а
                        // папку с чужим содержимым оставляем.
                        var foreign = ClientFolderInspector.FindForeignEntries(_clientPath, limit: int.MaxValue);
                        try
                        {
                            if (foreign.Count == 0)
                            {
                                Directory.Delete(_clientPath, true);
                                AddLog("   ✅ Папка клиента удалена");
                            }
                            else
                            {
                                ClientFolderInspector.DeleteOwnEntries(_clientPath);
                                AddLog($"   ✅ Файлы клиента удалены; в папке оставлены посторонние файлы ({foreign.Count}): {_clientPath}");
                            }
                        }
                        catch (Exception ex) { AddLog($"   ⚠️ Папка клиента: {ex.Message}"); }
                    }
                    else
                    {
                        AddLog("   ℹ️ Папка клиента не найдена");
                    }

                    string[] desktops = {
                        Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                        Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
                    };
                    string[] startMenuRoots = {
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"),
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs")
                    };
                    var keptShortcuts = ClientShortcutCleaner.Clean(desktops, startMenuRoots, _clientPath);
                    foreach (string kept in keptShortcuts)
                        AddLog($"   ℹ️ Ярлык оставлен — он ведёт не в папку клиента: {kept}");
                    AddLog("   ✅ Ярлыки клиента проверены");

                    try
                    {
                        using var runKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", writable: true);
                        runKey?.DeleteValue("Ven4Tools", throwOnMissingValue: false);
                        runKey?.DeleteValue("Ven4Tools Client", throwOnMissingValue: false);
                        AddLog("   ✅ Записи автозапуска клиента удалены");
                    }
                    catch (Exception ex) { AddLog($"   ⚠️ Реестр: {ex.Message}"); }

                    // Корневую папку %LocalAppData%\Ven4Tools не трогаем: в ней лежат
                    // настройки и логи работающего лаунчера. Пустую папку клиента обратно
                    // НЕ создаём: «удалить» должно означать «удалить», а не «оставить
                    // пустой каталог в Документах». Установка создаст её заново сама.
                });
            }
            catch (Exception ex)
            {
                // async void: исключение отсюда уронило бы весь лаунчер.
                AddLog($"   ⚠️ Удаление прервано: {ex.Message}");
            }

            Dispatcher.Invoke(() =>
            {
                // Не просто переключаем кнопку: CheckExistingClient обновляет ЕЩЁ и
                // подпись «Текущая версия». Раньше здесь стоял голый
                // SetLaunchButtonState — кнопка честно становилась «Загрузить», а рядом
                // продолжала висеть версия только что удалённого клиента.
                // quiet — строку «клиент не найден» в журнал не пишем, там уже есть
                // отчёт об удалении.
                CheckExistingClient(quiet: true);
                _clientUpdateAvailable = false;
                btnDeleteClient.IsEnabled = true;
            });

            AddLog("✅ Удаление завершено");
        }
    }
}
