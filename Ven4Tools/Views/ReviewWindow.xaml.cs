using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Ven4Tools.Services;
using Ven4Tools.ViewModels;

namespace Ven4Tools.Views;

public partial class ReviewWindow : Window
{
    internal string? Page { get; private set; }
    private readonly OverviewViewModel _overview = new();

    public ReviewWindow()
    {
        InitializeComponent();
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 24);
        MaxWidth = Math.Max(MinWidth, SystemParameters.WorkArea.Width - 24);
        _overview.Refresh();
        var state = WeeklyReview.Read();
        EnabledBox.IsChecked = state.Enabled;
        CheckDisks.IsChecked = state.CheckDisks;
        Loaded += (_, _) => RefreshUndo();
        var culture = CultureInfo.GetCultureInfo(Tr("Понедельник") == "Monday" ? "en-US" : "ru-RU");
        CheckStartup.IsChecked = state.CheckStartup;
        CheckUpdates.IsChecked = state.CheckUpdates;
        for (int i = 0; i < 7; i++)
            Days.Children.Add(new CheckBox
            {
                Content = culture.DateTimeFormat.GetAbbreviatedDayName((DayOfWeek)((i + 1) % 7)),
                IsChecked = state.Days == 0 ? i == state.Day : (state.Days & (1 << i)) != 0,
                Margin = new Thickness(0, 0, 14, 0)
            });
        Hour.ItemsSource = Enumerable.Range(0, 24).Select(i => $"{i:00}").ToList();
        Minute.ItemsSource = Enumerable.Range(0, 60).Select(i => $"{i:00}").ToList();
        Minute.SelectedIndex = state.Minute;
        Hour.SelectedIndex = state.Hour;
        var recovery = DebloatUndoService.Default;
        Undo.Text = recovery.BrokenMessage ?? Tr($"Сохранено изменений Windows: {recovery.RecordedTweaks().Count}");
        Refresh();
    }

    private void RefreshUndo()
    {
        if (Owner is not MainWindow main || main.EnsureDebloaterTab().DataContext is not DebloaterViewModel vm) return;
        RecordedChanges.Children.Clear();
        foreach (var item in vm.Restorable())
        {
            var button = new Button { Content = Tr($"Вернуть · {item.Name}"), Margin = new Thickness(0, 4, 0, 0),
                ToolTip = Tr("После подтверждения вернёт исходное значение.") };
            button.Click += async (_, _) =>
            {
                RecordedChanges.IsEnabled = false;
                try { await vm.UndoAsync(item); RefreshUndo(); Undo.Text = vm.StatusText; }
                finally { RecordedChanges.IsEnabled = true; }
            };
            RecordedChanges.Children.Add(button);
        }
    }

    private string _key = "";

    private void Refresh()
    {
        var state = WeeklyReview.Read();
        var pending = PendingInstallQueue.Default.Peek(DateTime.UtcNow);
        Resume.Visibility = pending == null ? Visibility.Collapsed : Visibility.Visible;
        Apps.Visibility = _overview.AppUpdatesNeedAttention ? Visibility.Visible : Visibility.Collapsed;
        Windows.Visibility = _overview.WindowsUpdateNeedsAttention ? Visibility.Visible : Visibility.Collapsed;
        string[] entries = [
            pending == null ? "" : Tr($"Осталось установить программ: {pending.AppIds.Count}"),
            _overview.AppUpdatesNeedAttention ? _overview.AppUpdatesStatus : "",
            _overview.WindowsUpdateNeedsAttention ? _overview.WindowsUpdateStatus : "",
            state.LastRun == null ? "" : Tr("Готов отчёт о состоянии компьютера")
        ];
        string text = string.Join(Environment.NewLine, entries.Where(t => t.Length > 0));
        var events = NoticeHistory.Default.Read();
        Timeline.Text = string.Join(Environment.NewLine + Environment.NewLine,
            events.Select(x => $"{x.Utc.ToLocalTime():dd.MM HH:mm}  ·  {x.Title}\n{x.Body}"));
        if (text.Length == 0 && events.Length > 0) text = events[0].Title;
        _key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{events.FirstOrDefault()?.Utc.Ticks}|{pending?.StartedUtc.Ticks}|{state.LastRun?.Ticks}|{text}")));
        ReadButton.IsEnabled = text.Length > 0 && state.ReadKey != _key;
        Notices.Text = text.Length == 0 ? Tr("Новых уведомлений нет") :
            ReadButton.IsEnabled ? text : Tr("Прочитано") + Environment.NewLine + text;
        Next.Text = state.Due is { } due ? Tr($"Следующий отчёт: {due:dd.MM.yyyy HH:mm}") : Tr("Расписание выключено");
        Report.Text = state.LastRun is { } run
            ? Tr($"Отчёт за {run:dd.MM.yyyy HH:mm}") + Environment.NewLine +
              (state.FreeBytes is long bytes ? Tr($"Свободно на диске Windows: {bytes / 1073741824d:F1} ГБ") : Tr("Нет данных о диске")) +
              Environment.NewLine + Tr($"В очереди: {state.Pending} · Ошибок за неделю: {state.Failures}")
            : Tr("Проверка ещё не выполнялась");
        if (!string.IsNullOrEmpty(state.DiskResult)) Report.Text += Environment.NewLine + state.DiskResult;
        if (state.StartupCount is int startup) Report.Text += Environment.NewLine +
            (startup < 0 ? Tr("Автозагрузка недоступна") : Tr($"В автозагрузке включено задач: {startup}"));
        if (state.UpdateCount is int count) Report.Text += Environment.NewLine +
            (count < 0 ? Tr("Обновления программ не проверены") : Tr($"Обновлений программ: {count}"));
        Report.Text += Environment.NewLine + _overview.WindowsUpdateStatus;
    }

    private void MarkRead(object sender, RoutedEventArgs e)
    {
        if ((WeeklyReview.Read() with { ReadKey = _key }).Save()) Refresh();
        else Notices.Text = Tr("Не удалось сохранить настройки");
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        int days = Days.Children.OfType<CheckBox>().Select((x, i) => x.IsChecked == true ? 1 << i : 0).Sum();
        if (days == 0 && EnabledBox.IsChecked == true) { Next.Text = Tr("Выберите хотя бы один день."); return; }
        if (Minute.SelectedIndex < 0 || Hour.SelectedIndex < 0) return;
        if ((WeeklyReview.Read().Configure(EnabledBox.IsChecked == true, 0, Hour.SelectedIndex, DateTime.Now, days, Minute.SelectedIndex) with
            { CheckDisks = CheckDisks.IsChecked == true, CheckStartup = CheckStartup.IsChecked == true, CheckUpdates = CheckUpdates.IsChecked == true }).Save()) Refresh();
        else Next.Text = Tr("Не удалось сохранить настройки");
    }

    private async void Run(object sender, RoutedEventArgs e)
    {
        RunReport.IsEnabled = false;
        Report.Text = Tr("Проверяю…");
        try
        {
            if (await WeeklyReview.RunAsync(true, CheckDisks.IsChecked == true, CheckStartup.IsChecked == true, CheckUpdates.IsChecked == true)) Refresh();
            else Report.Text = Tr("Не удалось сохранить отчёт. Повторите проверку.");
        }
        finally { RunReport.IsEnabled = true; }
    }

    private void Go(object sender, RoutedEventArgs e)
    {
        Page = (string)((Button)sender).Tag;
        DialogResult = true;
    }
}
