using Ven4Tools.Models;
using Ven4Tools.Services;
using Ven4Tools.Services.DiskBenchmark;

namespace Ven4Tools.Tests;

/// <summary>Показ совпадает с действием: итог очистки диска, температура дисков, свободное место теста.</summary>
public sealed class HonestOutcomeTests
{
    [Theory]
    [InlineData(5, 0, true)]
    [InlineData(5, 3, true)]
    [InlineData(0, 0, true)]     // удалять было нечего
    [InlineData(0, 3, false)]    // всё занято
    public void ФайлыСчитаютсяОчищенными(int deleted, int skipped, bool expected) =>
        Assert.Equal(expected, DiskCleanupService.FilesCleaned(deleted, skipped));

    [Fact]
    public void КатегорияОчисткиДиска_ТолькоЕслиЕёОбработчикОтработал()
    {
        var thumbs = DiskCleanupService.Categories.First(c => c.Id == "thumbnails");
        Assert.True(DiskCleanupService.CleanMgrRan(thumbs, new[] { "thumbnail cache" }));
        Assert.False(DiskCleanupService.CleanMgrRan(thumbs, new[] { "Previous Installations" }));
        Assert.False(DiskCleanupService.CleanMgrRan(thumbs, Array.Empty<string>()));
    }

    [Fact]
    public void ТемператураДиска_СводныйДатчикПервым_ПорогиНеПоказания()
    {
        RawSensor T(string name, float? value) => new(SensorDevice.Storage, "SSD", SensorKind.Temperature, name, value);

        Assert.Equal(41f, HardwareSnapshotBuilder.DiskTemperature(new[]
        {
            T("Warning Temperature", 80), T("Temperature #2", 63), T("Composite Temperature", 41)
        }));
        Assert.Null(HardwareSnapshotBuilder.DiskTemperature(new[] { T("Critical Temperature", 85), T("Temperature", null) }));
    }

    [Fact]
    public void СвободноеМесто_ПроверяетсяПоСвежемуЗначению()
    {
        const long gb = 1024L * 1024 * 1024;
        var volume = new BenchmarkVolumeInfo { Letter = "Q:", IsReady = true, TotalBytes = 100 * gb, FreeBytes = gb };

        Assert.False(BenchmarkWarningService.TryValidateFreeSpace(volume, gb, out _));
        Assert.True(BenchmarkWarningService.TryValidateFreeSpace(volume, gb, 50 * gb, out string error));
        Assert.Equal("", error);
    }

    // Под буквой другой том (или его нет) — остаётся значение из списка накопителей.
    [Fact]
    public void СвободноеМесто_ДругойТом_БерётсяИзСписка()
    {
        var volume = new BenchmarkVolumeInfo { Letter = "C:", IsReady = true, TotalBytes = 100, FreeBytes = 50 };
        Assert.Equal(50, BenchmarkWarningService.ReadFreeBytes(volume));
    }
}
