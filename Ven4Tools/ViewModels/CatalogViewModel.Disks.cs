using System;
using System.IO;
using System.Linq;
using Ven4Tools.Models;
using Ven4Tools.Services;

namespace Ven4Tools.ViewModels
{
    // Выбор диска установки и подсчёт требуемого/свободного места.
    // Часть CatalogViewModel.
    public sealed partial class CatalogViewModel
    {
        // ── Диск установки ──────────────────────────────────────────────────────

        private string _spaceStatus = "";
        public string SpaceStatus { get => _spaceStatus; set => SetField(ref _spaceStatus, value); }

        private DiskOption? _selectedDisk;
        public DiskOption? SelectedDisk
        {
            get => _selectedDisk;
            set
            {
                if (SetField(ref _selectedDisk, value) && value != null)
                {
                    SelectedInstallDrive = value.Name + "\\";
                    UpdateSpaceStatus();
                }
            }
        }

        private void LoadAvailableDisks()
        {
            try
            {
                string? current = SelectedDisk?.Name;
                string systemDrive = Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\') ?? "C:";
                var drives = DriveInfo.GetDrives()
                    .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
                    .Select(d => new DiskOption(d.RootDirectory.FullName.TrimEnd('\\'),
                        $"{d.Name.TrimEnd('\\')} ({Helpers.SizeFormatter.BytesToGBWhole(d.AvailableFreeSpace)} свободно)"))
                    .ToList();

                AvailableDisks.Clear();
                foreach (var d in drives) AvailableDisks.Add(d);

                SelectedDisk = drives.FirstOrDefault(d => d.Name == current)
                    ?? drives.FirstOrDefault(d => d.Name == systemDrive)
                    ?? drives.FirstOrDefault();
            }
            catch (Exception ex) { Log($"⚠️ Ошибка получения списка дисков: {ex.Message}"); }
        }

        private void UpdateDiskSpaceInfo()
        {
            try
            {
                string disk = SelectedInstallDrive.TrimEnd('\\');
                var drive = new DriveInfo(disk);
                if (drive.IsReady)
                    SpaceStatus = $"💾 Диск {disk} | Свободно: {Helpers.SizeFormatter.BytesToGBWhole(drive.AvailableFreeSpace)} / {Helpers.SizeFormatter.BytesToGBWhole(drive.TotalSize)}";
            }
            catch (Exception ex) { Log($"⚠️ Ошибка обновления информации о диске: {ex.Message}"); }
        }

        private void UpdateSpaceStatus()
        {
            try
            {
                // Размеры уже сняла проверка доступности; недоступное ставиться не будет.
                var selected = Apps.Where(a => a.IsSelected && a.IsSelectable).ToList();
                if (selected.Count == 0)
                {
                    UpdateDiskSpaceInfo();
                    return;
                }
                long totalRequired = RequiredMegabytes(selected);

                string disk = SelectedInstallDrive.TrimEnd('\\');
                var drive = new DriveInfo(disk);
                if (drive.IsReady)
                {
                    long availableMB = drive.AvailableFreeSpace / 1024 / 1024;
                    SpaceStatus = availableMB >= totalRequired
                        ? $"💾 Диск {disk} | Требуется: ~{totalRequired} МБ | Доступно: {Helpers.SizeFormatter.BytesToMBWhole(drive.AvailableFreeSpace)} ✅"
                        : $"💾 Диск {disk} | Требуется: ~{totalRequired} МБ | Доступно: {Helpers.SizeFormatter.BytesToMBWhole(drive.AvailableFreeSpace)} ❌ Мало места!";
                }
            }
            catch (Exception ex) { Log($"⚠️ Ошибка проверки места: {ex.Message}"); }
        }

        internal static long RequiredMegabytes(System.Collections.Generic.IEnumerable<AppRowViewModel> rows) =>
            rows.Sum(r => r.AvailableSizeMB > 0 ? r.AvailableSizeMB : InstallSizeDefaults.UnknownSizeMB);
    }
}
