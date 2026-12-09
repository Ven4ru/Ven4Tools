using System;
using System.Collections.Generic;

namespace Ven4Tools.ViewModels
{
    /// <summary>
    /// Сортировка строк версий для «Установленных». Раньше версии сравнивались как текст:
    /// «10.0» вставала раньше «9.1», а «1.10» — раньше «1.9». Здесь части версии
    /// (через «.», «-», «_», «+» и пробел) сравниваются как числа, если обе части числа,
    /// иначе как текст без учёта регистра. Версии, начинающиеся не с цифры («Unknown»,
    /// «&lt; 1.0», пусто), идут после настоящих.
    /// </summary>
    internal sealed class NaturalVersionComparer : IComparer<string?>
    {
        public static readonly NaturalVersionComparer Instance = new();

        private static readonly char[] Separators = { '.', '-', '_', '+', ' ' };

        public int Compare(string? x, string? y)
        {
            x = x?.Trim() ?? "";
            y = y?.Trim() ?? "";
            bool xNumeric = x.Length > 0 && char.IsDigit(x[0]);
            bool yNumeric = y.Length > 0 && char.IsDigit(y[0]);
            if (xNumeric != yNumeric) return xNumeric ? -1 : 1;
            if (!xNumeric) return StringComparer.OrdinalIgnoreCase.Compare(x, y);

            string[] xs = x.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            string[] ys = y.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < Math.Min(xs.Length, ys.Length); i++)
            {
                int c = ulong.TryParse(xs[i], out ulong a) && ulong.TryParse(ys[i], out ulong b)
                    ? a.CompareTo(b)
                    : StringComparer.OrdinalIgnoreCase.Compare(xs[i], ys[i]);
                if (c != 0) return c;
            }
            return xs.Length.CompareTo(ys.Length);
        }
    }
}
