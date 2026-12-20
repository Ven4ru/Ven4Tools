using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Ven4Tools.Services;

namespace Ven4Tools.Views;

internal sealed record TaskLink(string Page, string Title, string Hint)
{
    private static readonly TaskLink[] Pages =
    [
        new("catalog", "Установить программы", "Каталог, категории, наборы и избранное"),
        new("diagnostics", "Проверить компьютер", "Тормозит компьютер, ошибки, диски и батарея"),
        new("disk", "Освободить место на диске", "Мало места, очистка файлов, кто держит файл"),
        new("offline", "Офлайн-флешка", "Проверить кэш и собрать переносной набор программ"),
        new("kit", "Подготовиться к переустановке Windows", "Перенос программ, драйверов и сетей на флешку"),
        new("updates", "Обновить программы", "Доступные обновления установленных приложений"),
        new("debloater", "Убрать рекламу и лишние приложения", "Реклама, рекомендации Windows, ИИ и восстановление"),
        new("startup", "Настроить автозагрузку", "Медленный запуск компьютера"),
        new("personal", "Изменить оформление", "Персонализация Windows, Пуск и возврат настроек"),
        new("network", "Проверить сеть", "Интернет, Wi-Fi и соединение"),
        new("windowsupdate", "Обновить Windows", "Центр обновления и восстановление системы"),
        new("history", "История установки", "Повторить установку программы"),
        new("review", "Обслуживание компьютера", "Уведомления, еженедельный отчёт и центр восстановления"),
        new("settings", "Открыть настройки", "Параметры Ven4Tools")
    ];

    internal static TaskLink[] Find(string query)
    {
        var words = query.Trim().Trim('\uFEFF').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return Pages.Concat(ReadySets.All.Select(s => new TaskLink("set:" + s.Key, s.Title, s.Description)))
            .Select(item => new TaskLink(item.Page, Tr(item.Title), Tr(item.Hint)))
            .Where(item => words.All(word => (item.Title + " " + item.Hint).Contains(word, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
    }
}

public partial class TaskSearchWindow : Window
{
    internal string? Selection { get; private set; }

    public TaskSearchWindow()
    {
        InitializeComponent();
        Refresh();
        Loaded += (_, _) => Query.Focus();
    }

    private void Filter(object sender, TextChangedEventArgs e) => Refresh();

    private void Refresh()
    {
        if (Results == null) return;
        var matches = TaskLink.Find(Query.Text);
        Results.ItemsSource = matches;
        Results.SelectedIndex = matches.Length > 0 ? 0 : -1;
        Empty.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (matches.Length > 0) Results.ScrollIntoView(matches[0]);
    }

    private void Choose(object sender, RoutedEventArgs e) => Accept(((Button)sender).DataContext as TaskLink);

    private void Accept(TaskLink? link)
    {
        if (link == null) return;
        Selection = link.Page;
        DialogResult = true;
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { DialogResult = false; return; }
        if (e.Key == Key.Enter) { Accept((Keyboard.FocusedElement as Button)?.DataContext as TaskLink ?? Results.SelectedItem as TaskLink); return; }
        if (e.Key is not (Key.Up or Key.Down) || Results.Items.Count == 0) return;
        e.Handled = true;
        Results.SelectedIndex = Math.Clamp(Results.SelectedIndex + (e.Key == Key.Up ? -1 : 1), 0, Results.Items.Count - 1);
        Results.ScrollIntoView(Results.SelectedItem);
        Query.Focus();
    }
}
