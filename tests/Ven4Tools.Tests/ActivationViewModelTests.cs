using Ven4Tools.ViewModels;

namespace Ven4Tools.Tests;

/// <summary>
/// Логика вкладки состояния лицензий. Реальные WMI-запросы и запуск OSPP.VBS
/// (CheckActivationStatusAsync) здесь не проверяются — только конструирование,
/// биндинг-состояние и построение WMI-запроса как строки.
/// </summary>
public class ActivationViewModelTests
{
    /// <summary>
    /// Вкладка только показывает состояние лицензий. Команд, которые что-то открывают
    /// или запускают ради активации, у неё быть не должно.
    /// </summary>
    [Fact]
    public void Вкладка_ТолькоПоказываетСтатус_БезКомандАктивации()
    {
        var commands = typeof(ActivationViewModel).GetProperties()
            .Where(p => p.PropertyType == typeof(RelayCommand))
            .Select(p => p.Name)
            .ToArray();

        Assert.Equal(new[] { nameof(ActivationViewModel.CheckStatusCommand) }, commands);
    }

    /// <summary>
    /// Вкладка «Лицензия» никуда не ведёт: в её разметке нет внешних ссылок.
    /// </summary>
    [Fact]
    public void ВкладкаЛицензия_БезВнешнихСсылок()
    {
        string tab = Path.Combine(RepositoryRoot(), "Ven4Tools", "Views", "Tabs", "ActivationTab.xaml");
        string xaml = File.ReadAllText(tab);

        Assert.DoesNotContain("NavigateUri", xaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<Hyperlink", xaml, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Разметка клиента не обещает активацию среди возможностей: строка может остаться
    /// в «О программе» или на соседней вкладке.
    /// </summary>
    [Fact]
    public void Разметка_НеОбещаетАктивацию()
    {
        string client = Path.Combine(RepositoryRoot(), "Ven4Tools");
        var forbidden = new[] { "Активация Windows и Office", "Перейдите к активации" };

        var hits = Directory.EnumerateFiles(client, "*.xaml", SearchOption.AllDirectories)
            .Where(file => !file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                        && !file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            .SelectMany(file => forbidden
                .Where(word => File.ReadAllText(file).Contains(word, StringComparison.OrdinalIgnoreCase))
                .Select(word => $"{Path.GetFileName(file)}: {word}"))
            .ToArray();

        Assert.Empty(hits);
    }

    private static string RepositoryRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    [Fact]
    public void WindowsStatusText_ИOfficeStatusText_ПоУмолчанию_Проверка()
    {
        var vm = new ActivationViewModel();

        Assert.Equal("Проверка...", vm.WindowsStatusText);
        Assert.Equal("Проверка...", vm.OfficeStatusText);
    }

    [Fact]
    public void IsCheckingStatus_ПоУмолчанию_False_КомандаДоступна()
    {
        var vm = new ActivationViewModel();

        Assert.False(vm.IsCheckingStatus);
        Assert.True(vm.CheckStatusCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(1, "✅ Активирована", true)]
    [InlineData(0, "❌ Не активирована", false)]
    [InlineData(5, "❌ Не активирована — Windows показывает напоминания об активации", false)]
    [InlineData(4, "❌ Не прошла проверку подлинности", false)]
    [InlineData(2, "⚠️ Пробный период — активация ещё не выполнена", null)]
    [InlineData(3, "⚠️ Пробный период — активация ещё не выполнена", null)]
    [InlineData(6, "⚠️ Пробный период — активация ещё не выполнена", null)]
    [InlineData(42, "⚠️ Неизвестно", null)]
    public void DescribeWindowsLicense_КаждыйКодLicenseStatus_СвойТекст(int status, string text, bool? activated)
    {
        var described = ActivationViewModel.DescribeWindowsLicense(status);

        Assert.Equal(text, described.Text);
        Assert.Equal(activated, described.Activated);
    }

    [Fact]
    public void CreateLicensingSearcher_СтроитЗапросПоSoftwareLicensingProduct()
    {
        var searcher = ActivationViewModel.CreateLicensingSearcher();

        Assert.Contains("SoftwareLicensingProduct", searcher.Query.QueryString);
        Assert.Contains("LicenseStatus", searcher.Query.QueryString);
        Assert.Contains("PartialProductKey IS NOT NULL", searcher.Query.QueryString);
    }

    /// <summary>
    /// Без таймаута зависший WMI (служба sppsvc, повреждённый репозиторий) держал
    /// вкладку «Лицензия» в «Проверка...», а «Проверить статус» — выключенной навсегда.
    /// </summary>
    [Fact]
    public void CreateLicensingSearcher_ЗапросСТаймаутом()
    {
        using var searcher = ActivationViewModel.CreateLicensingSearcher();

        Assert.Equal(ActivationViewModel.LicensingQueryTimeout, searcher.Options.Timeout);
        Assert.True(searcher.Options.Timeout > TimeSpan.Zero && searcher.Options.Timeout <= TimeSpan.FromMinutes(1));
    }

    /// <summary>
    /// Начальная кисть статусов берётся из темы (ресурс TextPrimary), а когда
    /// WPF-<see cref="System.Windows.Application"/> не поднят — из фолбэка
    /// <see cref="System.Windows.Media.Brushes.White"/>. Юнит-тестовая среда —
    /// ровно этот случай: <c>Application.Current == null</c>, ни один тест
    /// проекта не создаёт Application. Тест закрепляет именно ветку фолбэка:
    /// без него замена хардкода #FFFFFFFF на ResolveDefaultStatusBrush()
    /// не покрыта ничем.
    /// </summary>
    [Fact]
    public void СтатусныеКисти_БезApplication_ПадаютВБелыйФолбэк()
    {
        Assert.Null(System.Windows.Application.Current);

        var vm = new ActivationViewModel();

        Assert.Same(System.Windows.Media.Brushes.White, vm.WindowsStatusBrush);
        Assert.Same(System.Windows.Media.Brushes.White, vm.OfficeStatusBrush);
    }
}
