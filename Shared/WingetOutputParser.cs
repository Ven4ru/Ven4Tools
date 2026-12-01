using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Ven4Tools.Shared
{
    /// <summary>
    /// Разбор текстового вывода winget: очистка от ANSI-последовательностей и
    /// распознавание строк таблицы. Общий для клиента (<c>WingetRunner</c> и все
    /// парсеры, которые им пользуются) и лаунчера (<c>UpdateBackgroundService</c>).
    /// Раньше существовал как две независимые байт-идентичные копии, и это
    /// уже приводило к реальному дефекту: ужесточение ANSI-шаблона попало только в
    /// клиентскую копию, из-за чего в выводе лаунчера оставался мусор, строка-
    /// разделитель «---» не находилась, счётчик обновлений возвращал 0 и лаунчер
    /// молча показывал «обновлений нет» (исправлено в 4.5.0).
    /// </summary>
    internal static class WingetOutputParser
    {
        // [0-9;?]* — параметры CSI включая private-mode '?'; lLM — cursor hide/show.
        // OSC закрывается либо BEL (\x07), либо ST (ESC \), а тело OSC не может
        // проглотить ESC — иначе последовательность смены заголовка окна, которую
        // winget шлёт при прогрессе, съедала весь остаток вывода до следующего BEL
        // вместе со строками таблицы. C1 CSI (\x9B) — однобайтовый вариант ESC[ в
        // наборе C1, второй способ закодировать то же самое, тоже вырезаем.
        private static readonly Regex _ansiRegex =
            new(@"\x1B(?:\[[0-9;?]*[mGKHFABCDsuJhlLM]|\][^\x07\x1B]*(?:\x07|\x1B\\)|[()][0-9A-Za-z])|\x9B[0-9;?]*[mGKHFABCDsuJhlLM]",
                RegexOptions.Compiled);

        /// <summary>Убирает ANSI escape-коды из вывода winget перед разбором.</summary>
        public static string StripAnsi(string s) => _ansiRegex.Replace(s, "");

        /// <summary>
        /// Строка-разделитель таблицы winget: под строкой заголовка колонок winget
        /// печатает строку из дефисов (с пробелами между колонками). Единый строгий
        /// критерий для всех парсеров вывода winget: непустая строка только из дефисов
        /// и пробелов, минимум с одним дефисом. Стро́же прежнего line.Contains("--"),
        /// который ложно срабатывал на строках данных с двойным дефисом.
        /// </summary>
        public static bool IsTableSeparator(string line)
        {
            string t = line.Trim();
            return t.Length > 0 && t.Contains('-') && t.All(c => c == '-' || c == ' ');
        }

        // Внутренний разрыв в 2+ пробела — признак выравнивания колонок таблицы winget.
        private static readonly Regex _columnGapRegex =
            new(@"\S {2,}\S", RegexOptions.Compiled);

        /// <summary>
        /// Строка данных таблицы winget (в отличие от строки-суммарника футера).
        /// Единый локаленезависимый критерий для парсеров вывода winget: любая строка
        /// таблицы содержит хотя бы один внутренний разрыв в 2 и более пробела, которым
        /// winget выравнивает колонки, а футер — одно предложение без таких разрывов.
        ///
        /// Прежние парсеры отсекали футер по английским словам («N upgrades available»),
        /// хотя проект принципиально не передаёт --locale en-US: на русской Windows
        /// футер «Доступны обновления: 32.» под шаблон не подходил и попадал в таблицу
        /// как ещё одна строка обновления, завышая счётчик.
        /// </summary>
        public static bool IsTableRow(string line) => _columnGapRegex.IsMatch(line.Trim());

        // Идентификатор в строке таблицы; длинный winget обрезает многоточием.
        private static readonly Regex _rowIdRegex =
            new(@"^[A-Za-z0-9][A-Za-z0-9.+_\-]*…?$", RegexOptions.Compiled);

        /// <summary>
        /// То же по границам колонок заголовка. Ширина колонки равна самому длинному значению,
        /// поэтому единственная строка таблицы может состоять из одиночных пробелов:
        /// «Microsoft OneDrive Microsoft.OneDrive 26.101.1029.0006 26.212.1029.0006 winget».
        /// Разрыва в два пробела в ней нет, и такое обновление терялось.
        /// </summary>
        private static bool IsTableRow(string line, List<int> starts)
        {
            if (IsTableRow(line)) return true;
            if (starts.Count < 3 || line.Length <= starts[2]) return false;
            for (int i = 1; i < starts.Count && starts[i] < line.Length; i++)
                if (line[starts[i] - 1] != ' ' || line[starts[i]] == ' ') return false;
            return _rowIdRegex.IsMatch(Column(line, starts, 1)) && Column(line, starts, 2).Any(char.IsDigit);
        }

        // winget рисует индикатор хода, возвращая каретку: в одной строке с заголовком
        // остаются его обрывки. Настоящая строка — после последнего \r.
        private static string[] CleanLines(string rawOutput) =>
            StripAnsi(rawOutput).Split('\n').Select(line =>
            {
                string text = line.TrimEnd('\r');
                int carriage = text.LastIndexOf('\r');
                return carriage >= 0 ? text.Substring(carriage + 1) : text;
            }).ToArray();

        private static List<int> ColumnStarts(string[] lines, int sepIdx) =>
            sepIdx < 1 ? new List<int>() : Regex.Matches(lines[sepIdx - 1], @"\S+").Select(m => m.Index).ToList();

        /// <summary>
        /// Извлекает строки таблицы «winget upgrade» (между разделителем «---» и
        /// футером-суммарником) из сырого вывода. Раньше эта петля — не сами
        /// примитивы StripAnsi/IsTableSeparator/IsTableRow, а именно цикл, который ими
        /// пользуется — была продублирована ТРИЖДЫ: SystemViewModel.AppUpdates
        /// (клиент, единственная с юнит-тестами), UpdateBackgroundService клиента и
        /// UpdateBackgroundService лаунчера. Три места, где при следующем ужесточении
        /// критерия (как уже случилось однажды с ANSI-шаблоном) можно
        /// снова поправить не все копии разом.
        /// </summary>
        public static List<string> ParseUpgradeTableRows(string rawOutput)
        {
            var rows = new List<string>();
            if (string.IsNullOrWhiteSpace(rawOutput)) return rows;

            var lines = CleanLines(rawOutput);
            int sepIdx = Array.FindIndex(lines, IsTableSeparator);
            if (sepIdx < 0) return rows;
            var starts = ColumnStarts(lines, sepIdx);

            for (int i = sepIdx + 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (string.IsNullOrWhiteSpace(line)) break;
                if (IsTableSeparator(line)) continue;
                if (!IsTableRow(line, starts)) break;
                rows.Add(line.Trim());
            }
            return rows;
        }

        /// <summary>Строка таблицы «winget upgrade», разобранная по колонкам.</summary>
        public sealed record UpgradeEntry(string Name, string Id, string Version, string Available);

        private static readonly Regex _packageIdRegex =
            new(@"^[A-Za-z0-9][A-Za-z0-9.+_\-]*$", RegexOptions.Compiled);

        /// <summary>
        /// Разбирает таблицу «winget upgrade» в записи с идентификаторами пакетов.
        ///
        /// Границы колонок берутся из строки заголовка: winget выравнивает значения по
        /// началу названия колонки, а между самым длинным значением и следующей
        /// колонкой оставляет всего один пробел — делить строку по «двум и более
        /// пробелам» нельзя, имя и идентификатор слиплись бы. Названия колонок
        /// локализованы, поэтому важны только их позиции, а не текст.
        ///
        /// Запись, у которой идентификатор не похож на идентификатор пакета (усечён
        /// многоточием, сдвинут широкими символами в названии), пропускается: по
        /// такому значению обновлять нечего, а угадывать — значит обновить не то.
        /// </summary>
        public static List<UpgradeEntry> ParseUpgradeEntries(string rawOutput)
        {
            var entries = new List<UpgradeEntry>();
            if (string.IsNullOrWhiteSpace(rawOutput)) return entries;

            var lines = CleanLines(rawOutput);
            int sepIdx = Array.FindIndex(lines, IsTableSeparator);
            if (sepIdx < 1) return entries;

            var starts = ColumnStarts(lines, sepIdx);
            if (starts.Count < 4) return entries;

            for (int i = sepIdx + 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (string.IsNullOrWhiteSpace(line)) break;
                if (IsTableSeparator(line)) continue;
                if (!IsTableRow(line, starts)) break;

                // Перед колонкой обязан стоять пробел: иначе это середина сдвинутого идентификатора.
                string id = Column(line, starts, 1);
                if (!_packageIdRegex.IsMatch(id) || line[starts[1] - 1] != ' ') continue;

                entries.Add(new UpgradeEntry(
                    Column(line, starts, 0), id, Column(line, starts, 2), Column(line, starts, 3)));
            }
            return entries;
        }

        /// <summary>Найденный пакет «winget search».</summary>
        public sealed record SearchEntry(string Name, string Id, string Version);

        /// <summary>
        /// Разбирает таблицу «winget search» по колонкам заголовка. Строка, сдвинутая широкими
        /// знаками в названии, берётся делением по двум пробелам, как раньше. Одним таким
        /// делением обойтись нельзя: единственный найденный пакет в нём терялся.
        /// </summary>
        public static List<SearchEntry> ParseSearchEntries(string rawOutput)
        {
            var entries = new List<SearchEntry>();
            if (string.IsNullOrWhiteSpace(rawOutput)) return entries;

            var lines = CleanLines(rawOutput);
            int sepIdx = Array.FindIndex(lines, IsTableSeparator);
            if (sepIdx < 0) return entries;
            var starts = ColumnStarts(lines, sepIdx);

            foreach (string line in lines.Skip(sepIdx + 1))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;

                string name, id, version;
                if (IsTableRow(line, starts) && IsDottedId(line, starts))
                    (name, id, version) = (Column(line, starts, 0), Column(line, starts, 1), Column(line, starts, 2));
                else
                {
                    var parts = Regex.Split(line.Trim(), @"\s{2,}");
                    if (parts.Length < 2) continue;
                    (name, id, version) = (parts[0].Trim(), parts[1].Trim(), parts.Length > 2 ? parts[2].Trim() : "");
                }
                // Настоящий идентификатор winget содержит точку и букву, но не пробел; без буквы
                // это версия, попавшая на его место в сдвинутой строке.
                if (!id.Contains('.') || !id.Any(char.IsLetter) || !_packageIdRegex.IsMatch(id)) continue;
                entries.Add(new SearchEntry(name, id, version));
            }
            return entries;
        }

        // Колонка идентификатора на своём месте: перед ней пробел и внутри — идентификатор.
        private static bool IsDottedId(string line, List<int> starts)
        {
            if (starts.Count < 3 || starts[1] >= line.Length || line[starts[1] - 1] != ' ') return false;
            string id = Column(line, starts, 1);
            return id.Contains('.') && _packageIdRegex.IsMatch(id);
        }

        private static string Column(string line, List<int> starts, int index)
        {
            int from = starts[index];
            if (from >= line.Length) return "";
            int to = index + 1 < starts.Count ? Math.Min(starts[index + 1], line.Length) : line.Length;
            return line.Substring(from, to - from).Trim();
        }
    }
}
