using System;
using System.Linq;

namespace Ven4Tools.Services
{
    /// <summary>
    /// Распознаёт зависшую установку по отсутствию признаков работы.
    /// Чистая логика без процессов и диска — тестируется отдельно (см. InstallStallDetectorTests).
    /// </summary>
    /// <remarks>
    /// Найдено на стенде 16.10.2026: одно зависшее скачивание winget (обрыв соединения,
    /// окно установщика, которого нет на экране) навсегда останавливало тихую
    /// установку всего набора — клиент ждал winget без срока. Простой общий тайм-аут
    /// не годится: Visual Studio честно ставится 20–40 минут. Поэтому признак зависания —
    /// «показатель активности» не меняется дольше <see cref="IdleLimit"/>, а общий
    /// предел <see cref="HardLimit"/> лишь страхует от бесконечного медленного цикла.
    /// </remarks>
    internal sealed class InstallStallDetector
    {
        public TimeSpan IdleLimit { get; }
        public TimeSpan HardLimit { get; }

        private readonly DateTime _startedUtc;
        private readonly long _ioNoise;
        private DateTime _lastChangeUtc;
        private long? _lastIo;
        private long _lastFolder;
        private string _lastProgress = "";

        /// <param name="ioNoise">
        /// Сколько байт ввода-вывода между замерами ещё не считается работой. Строки хода,
        /// которые программа печатает в перенаправленный вывод, — тоже ввод-вывод: без порога
        /// застывшая загрузка, рисующая один и тот же ход, выглядела бы живой.
        /// </param>
        public InstallStallDetector(DateTime startedUtc, TimeSpan idleLimit, TimeSpan hardLimit, long ioNoise = 0)
        {
            _startedUtc = startedUtc;
            _lastChangeUtc = startedUtc;
            _ioNoise = ioNoise;
            IdleLimit = idleLimit;
            HardLimit = hardLimit;
        }

        /// <summary>
        /// Принимает очередной замер: байты ввода-вывода дерева процессов и, отдельно, размер
        /// папки загрузки (его изменение — всегда работа, порог шума на него не действует). Изменение
        /// чисел в строке хода (<see cref="ProgressDigits"/>) — тоже работа: Microsoft Store и
        /// потоковый MSIX качает служба Windows, ни байтов winget, ни файлов там нет.
        /// Возвращает причину остановки или null, если ждать дальше.
        /// </summary>
        public string? Observe(DateTime nowUtc, long io, long folder = 0, string progress = "")
        {
            if (_lastIo is not { } lastIo || Math.Abs(io - lastIo) > _ioNoise || folder != _lastFolder || progress != _lastProgress)
                _lastChangeUtc = nowUtc;
            // Сравнение с прошлым замером, а не с последним значимым: иначе мелкий шум
            // копился бы и рано или поздно превышал порог.
            _lastIo = io;
            _lastFolder = folder;
            _lastProgress = progress;
            if (nowUtc - _startedUtc >= HardLimit)
                return $"установка идёт дольше {(int)HardLimit.TotalMinutes} мин";
            if (nowUtc - _lastChangeUtc >= IdleLimit)
                return $"{(int)IdleLimit.TotalMinutes} мин без признаков работы";
            return null;
        }

        /// <summary>Цифры последней строки хода; застывшая загрузка рисует их одними и теми же.</summary>
        internal static string ProgressDigits(string? line)
        {
            if (string.IsNullOrEmpty(line)) return "";
            string text = WingetRunner.StripAnsi(line).TrimEnd('\r', ' ');
            return new string(text.Substring(text.LastIndexOf('\r') + 1).Where(char.IsAsciiDigit).ToArray());
        }
    }
}
