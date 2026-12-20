using System;

namespace Ven4Tools.Launcher.Services;

internal sealed class TransferMeter
{
    private long _start = -1;
    private long _baseline;
    private long _last = -1;
    private long _previous;

    internal sealed record Sample(long Received, int? Percent, double? Speed, long? Seconds)
    {
        public string Display()
        {
            string value = Percent.HasValue ? $"{Percent}%" : $"{Received / 1048576d:0.0} MB";
            if (Speed is > 0) value += $"   ·   {Speed / 1048576d:0.00} MB/s";
            if (Seconds is > 0) value += $"   ·   ≈ {Seconds / 60}:{Seconds % 60:00}";
            return value;
        }
    }

    internal Sample? Measure(long bytes, long? total, long now)
    {
        // При докачке сохранённый объём не входит в скорость новой передачи.
        if (_start < 0 || bytes < _previous)
        {
            _start = now;
            _baseline = bytes;
            _last = -1;
        }
        _previous = bytes;
        if (_last >= 0 && now - _last < 250 && bytes != total) return null;
        _last = now;
        double? speed = now - _start >= 500 ? (bytes - _baseline) * 1000d / (now - _start) : null;
        int? percent = total is > 0 ? (int)Math.Clamp(bytes * 100d / total.Value, 0, 100) : null;
        long? seconds = speed is > 0 && total > bytes ? (long)Math.Ceiling((total.Value - bytes) / speed.Value) : null;
        return new Sample(bytes, percent, speed, seconds);
    }
}
