using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace Ven4Tools.Services
{
    /// <summary>
    /// Замер «признаков работы» установки для <see cref="InstallStallDetector"/>:
    /// байты ввода-вывода процесса и всех его потомков плюс объём файлов в папке загрузки.
    /// Любая ошибка замера даёт просто меньшее число — сторож от этого только осторожнее
    /// (неизменный показатель лишь приближает срок, но не прерывает работающее раньше срока).
    /// </summary>
    internal static class ProcessActivityProbe
    {
        public static long Sample(int rootPid, string? downloadFolder)
        {
            long total = 0;
            try
            {
                foreach (int pid in TreeOf(rootPid))
                    total += IoBytes(pid);
            }
            catch { }
            if (!string.IsNullOrEmpty(downloadFolder))
                total += FolderBytes(downloadFolder);
            return total;
        }

        /// <summary>
        /// Есть ли у процесса или его потомков видимое главное окно. В тихом режиме
        /// окно означает, что программа ждёт ответа пользователя.
        /// </summary>
        public static bool HasVisibleWindow(int rootPid)
        {
            try
            {
                foreach (int pid in TreeOf(rootPid))
                {
                    try
                    {
                        using var p = System.Diagnostics.Process.GetProcessById(pid);
                        if (p.MainWindowHandle != IntPtr.Zero) return true;
                    }
                    catch { }
                }
            }
            catch { }
            return false;
        }

        /// <summary>Корень и все его потомки по снимку списка процессов.</summary>
        internal static List<int> TreeOf(int rootPid)
        {
            var parentOf = new Dictionary<int, int>();
            IntPtr snap = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
            if (snap == InvalidHandle) return new List<int> { rootPid };
            try
            {
                var entry = new ProcessEntry32 { dwSize = (uint)Marshal.SizeOf<ProcessEntry32>() };
                if (Process32First(snap, ref entry))
                {
                    do { parentOf[(int)entry.th32ProcessID] = (int)entry.th32ParentProcessID; }
                    while (Process32Next(snap, ref entry));
                }
            }
            finally { CloseHandle(snap); }

            var tree = new List<int> { rootPid };
            for (int i = 0; i < tree.Count; i++)
                foreach (var kv in parentOf)
                    if (kv.Value == tree[i] && kv.Key != tree[i] && !tree.Contains(kv.Key))
                        tree.Add(kv.Key);
            return tree;
        }

        private static long IoBytes(int pid)
        {
            IntPtr h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (h == IntPtr.Zero) return 0;
            try
            {
                return GetProcessIoCounters(h, out var c)
                    ? (long)(c.ReadTransferCount + c.WriteTransferCount + c.OtherTransferCount)
                    : 0;
            }
            finally { CloseHandle(h); }
        }

        /// <summary>
        /// Ввод-вывод Windows Installer: MSI ставит его служба, она вне дерева winget, и долгая
        /// честная установка иначе выглядела бы простоем.
        /// </summary>
        public static long MsiIoBytes()
        {
            long sum = 0;
            try
            {
                foreach (var p in System.Diagnostics.Process.GetProcessesByName("msiexec"))
                    using (p) sum += IoBytes(p.Id);
            }
            catch { }
            return sum;
        }

        /// <summary>
        /// Ввод-вывод служб, которые ставят MSIX: winget отдаёт им адрес пакета и ждёт молча, без
        /// загрузки в свою папку и без хода в перенаправленном выводе (Teams на медленном канале).
        /// Считается, только пока у winget нет установщика (и, у вызывающего, нет своей загрузки):
        /// зависшему чужие обновления Windows и Store сошли бы за работу.
        /// </summary>
        public static long MsixIoBytes(int wingetPid)
        {
            long sum = 0;
            try
            {
                if (TreeOf(wingetPid).Exists(pid => pid != wingetPid && !IsConsoleHost(pid))) return 0;
                using var services = new System.Management.ManagementObjectSearcher(
                    "SELECT ProcessId FROM Win32_Service WHERE State='Running' AND (Name='AppXSvc' OR Name='DoSvc')");
                var pids = new HashSet<int>();
                using var found = services.Get();
                foreach (System.Management.ManagementObject s in found)
                    using (s) pids.Add(Convert.ToInt32(s["ProcessId"]));
                foreach (int pid in pids)
                    if (pid > 0) sum += IoBytes(pid);
            }
            catch { }
            return sum;
        }

        private static bool IsConsoleHost(int pid)
        {
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById(pid);
                return p.ProcessName.Equals("conhost", StringComparison.OrdinalIgnoreCase);
            }
            catch { return true; } // уже завершился
        }

        private static long FolderBytes(string folder)
        {
            long sum = 0;
            try
            {
                if (!Directory.Exists(folder)) return 0;
                foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories))
                {
                    // Перечисление каталога не знает размера файла, открытого на запись: там он обновится
                    // только после закрытия, и растущая загрузка выглядела бы застывшей.
                    try { f.Refresh(); sum += f.Length; } catch { }
                }
            }
            catch { }
            return sum;
        }

        /// <summary>Размеры вложенных папок первого уровня; файлы в корне — под пустым именем.</summary>
        public static Dictionary<string, long> FolderSizes(string folder)
        {
            var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!Directory.Exists(folder)) return sizes;
                var root = new DirectoryInfo(folder);
                foreach (var d in root.EnumerateDirectories())
                    sizes[d.Name] = FolderBytes(d.FullName);
                foreach (var f in root.EnumerateFiles())
                {
                    try { f.Refresh(); sizes[""] = sizes.GetValueOrDefault("") + f.Length; } catch { }
                }
            }
            catch { }
            return sizes;
        }

        private const uint Th32csSnapProcess = 0x00000002;
        private const uint ProcessQueryLimitedInformation = 0x1000;
        private static readonly IntPtr InvalidHandle = new(-1);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry32
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "Process32FirstW")]
        private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "Process32NextW")]
        private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
