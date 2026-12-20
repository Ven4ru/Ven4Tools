using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Ven4Tools.Linux.Services;

namespace Ven4Tools.Linux;

// Автообновление самой программы: при запуске и по кнопке в «Настройках» ищется
// выпуск linux-v* на GitHub; найденный показывается карточкой над «Вашим набором».
public partial class MainWindow
{
    private LinuxRelease? _selfRelease;
    private InstallKind _selfKind;
    private bool _selfRestartPending;
    private bool _selfBusy;

    private void InitSelfUpdate()
    {
        SelfVersionLabel.Text = L.T("Версия Ven4Tools");
        SelfCheckButton.Content = L.T("Проверить обновление программы");
        SelfVersionText.Text = L.T("Установлена версия ") + SelfUpdate.Current;
    }

    private async Task CheckSelfUpdateAsync(bool manual)
    {
        if (_selfBusy || _selfRestartPending) return;
        SelfCheckButton.IsEnabled = false;
        try
        {
            if (manual) SelfVersionText.Text = L.T("Проверяю…");
            var release = await SelfUpdate.CheckAsync();
            if (release is null)
            {
                SelfVersionText.Text = L.T("Установлена последняя версия: ") + SelfUpdate.Current;
                return;
            }
            _selfRelease = release;
            _selfKind = await SelfUpdate.DetectKindAsync();
            ShowSelfUpdate();
            Log(L.T("Доступна новая версия Ven4Tools: ") + release.Version);
        }
        catch (Exception ex)
        {
            // При запуске без сети молчим: каталог уже сообщил «Нет связи с сервером»
            if (manual) SelfVersionText.Text = L.T("Не удалось проверить обновление: ") + ex.Message;
            Log(L.T("Проверка обновления программы: ") + ex.Message);
        }
        finally
        {
            SelfCheckButton.IsEnabled = true;
        }
    }

    private void ShowSelfUpdate()
    {
        if (_selfRelease is not { } r) return;
        var title = L.T("Доступна версия ") + r.Version;
        SelfUpdateTitle.Text = title;
        SelfVersionText.Text = title + " · " + L.T("установлена ") + SelfUpdate.Current;
        (SelfUpdateHint.Text, SelfUpdateButton.Content) = _selfKind switch
        {
            InstallKind.Deb or InstallKind.Rpm => (
                L.T("Пакет скачается с GitHub и проверится по подписи. Система спросит пароль."),
                L.T("Обновить Ven4Tools")),
            InstallKind.Portable => (
                L.T("Файл программы заменится на новый, проверенный по подписи. Пароль не нужен."),
                L.T("Обновить Ven4Tools")),
            _ => (
                L.T("Программа поставлена менеджером пакетов — обновите её им же или скачайте новую версию."),
                L.T("Открыть страницу выпуска")),
        };
        SelfUpdateSettingsButton.Content = SelfUpdateButton.Content;
        SelfUpdateCard.IsVisible = true;
        SelfUpdateSettingsButton.IsVisible = true;
    }

    private async void OnSelfCheck(object? sender, RoutedEventArgs e) => await CheckSelfUpdateAsync(manual: true);

    private async void OnSelfUpdate(object? sender, RoutedEventArgs e)
    {
        if (_selfRestartPending)
        {
            SelfUpdate.Restart();
            (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
            return;
        }
        if (_selfRelease is not { } release || _selfBusy || Busy) return;

        if (_selfKind == InstallKind.Managed)
        {
            OpenUrl(release.PageUrl);
            return;
        }

        _selfBusy = true;
        Busy = true;
        SelfUpdateButton.IsEnabled = SelfUpdateSettingsButton.IsEnabled = false;
        SelfUpdateHint.Text = L.T("Скачиваю и проверяю…");
        try
        {
            var file = await SelfUpdate.DownloadAsync(release, _selfKind, Log);
            var ok = file is not null && await SelfUpdate.ApplyAsync(_selfKind, file, release.Version, Log);
            if (ok)
            {
                _selfRestartPending = true;
                SelfUpdateTitle.Text = L.T("Новая версия установлена: ") + release.Version;
                SelfUpdateHint.Text = L.T("Перезапустите программу, чтобы перейти на новую версию.");
                SelfUpdateButton.Content = SelfUpdateSettingsButton.Content = L.T("Перезапустить");
                SelfVersionText.Text = SelfUpdateTitle.Text;
                Log(SelfUpdateTitle.Text);
            }
            else
            {
                SelfUpdateHint.Text = L.T("Обновить не получилось — подробности в «Центре активности».");
            }
        }
        catch (Exception ex)
        {
            SelfUpdateHint.Text = L.T("Обновить не получилось — подробности в «Центре активности».");
            Log(L.T("Обновление программы: ") + ex.Message);
        }
        finally
        {
            _selfBusy = false;
            Busy = false;
            SelfUpdateButton.IsEnabled = SelfUpdateSettingsButton.IsEnabled = true;
        }
    }

    private void OpenUrl(string url)
    {
        if (!url.StartsWith("https://github.com/Ven4ru/Ven4Tools/", StringComparison.Ordinal)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("xdg-open") { ArgumentList = { url }, UseShellExecute = false });
        }
        catch (Exception ex)
        {
            Log(url + " — " + ex.Message);
        }
    }
}
