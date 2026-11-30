using System;
using System.Collections.Generic;

namespace Ven4Tools.Services
{
    /// <summary>
    /// Распознаёт загрузку, которая раз за разом начинается заново: файл дорастает, пропадает
    /// и растёт с нуля. Активность при этом есть, поэтому <see cref="InstallStallDetector"/>
    /// её зависшей не считает (живой прогон 19.11.2026: пакет 761 МБ по кругу больше 40 минут).
    /// Чистая логика без диска — тестируется отдельно.
    /// </summary>
    internal sealed class DownloadLoopDetector
    {
        /// <summary>Один повтор — обычный обрыв сети, с третьей попытки ждать уже нечего.</summary>
        public const int RestartLimit = 2;
        private const long Significant = 10 * 1024 * 1024;

        private sealed class State
        {
            public long Peak;
            public bool Dropped;
            public int Restarts;
        }

        private readonly Dictionary<string, State> _folders = new(StringComparer.OrdinalIgnoreCase);

        /// <param name="sizes">
        /// Размеры папок загрузки по пакетам: у зависимостей свои папки, и их поочерёдная
        /// загрузка с удалением повтором не считается.
        /// </param>
        /// <returns>Причина остановки или null.</returns>
        public string? Observe(IReadOnlyDictionary<string, long> sizes)
        {
            foreach (var (name, size) in sizes)
                if (!_folders.ContainsKey(name)) _folders[name] = new State { Peak = size };

            foreach (var (name, s) in _folders)
            {
                long size = sizes.TryGetValue(name, out long v) ? v : 0;
                if (!s.Dropped && s.Peak >= Significant && size <= s.Peak / 2)
                {
                    s.Dropped = true;
                    s.Peak = size;
                }
                else if (s.Dropped && size >= Significant && size > s.Peak)
                {
                    s.Dropped = false;
                    s.Peak = size;
                    if (++s.Restarts >= RestartLimit)
                        return $"загрузка начиналась заново, раз: {s.Restarts}";
                }
                else if (size > s.Peak || s.Dropped)
                {
                    s.Peak = s.Dropped ? Math.Min(s.Peak, size) : size;
                }
            }
            return null;
        }
    }
}
