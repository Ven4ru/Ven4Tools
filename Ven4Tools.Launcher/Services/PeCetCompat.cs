// Services/PeCetCompat.cs
using System;
using System.Buffers.Binary;
using System.IO;

namespace Ven4Tools.Launcher.Services
{
    /// <summary>
    /// Флаг CET_COMPAT исполняемого файла: бит 0 записи отладочного каталога
    /// IMAGE_DEBUG_TYPE_EX_DLLCHARACTERISTICS (тип 20). Его ставит apphost .NET 10 по
    /// умолчанию; на Windows 10 без обновлений такой процесс падает при старте.
    /// Сборка лаунчера для Windows 10 без обновлений по нему узнаёт обычный клиент
    /// (с CET) на диске и в архиве, чтобы не оставить пользователю неработающую
    /// программу. Чистые функции без сети — покрыты unit-тестами.
    /// </summary>
    internal static class PeCetCompat
    {
        private const int DebugTypeExDllCharacteristics = 20;
        private const int CetCompatBit = 0x1;
        // Клиент и лаунчер — сотни КБ, а apphost не больше нескольких МБ;
        // больше читать не нужно и небезопасно.
        private const int MaxImageBytes = 64 * 1024 * 1024;

        /// <summary>true — у файла стоит CET_COMPAT; false — нет или файл не PE.</summary>
        public static bool IsCetCompatFile(string path)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return IsCetCompat(fs);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>То же для потока (например, записи zip-архива).</summary>
        public static bool IsCetCompat(Stream stream)
        {
            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (ms.Length + read > MaxImageBytes) return false;
                ms.Write(buffer, 0, read);
            }
            return IsCetCompat(ms.GetBuffer().AsSpan(0, (int)ms.Length));
        }

        /// <summary>Разбор образа PE (32 и 64 бит). Битый образ — false.</summary>
        public static bool IsCetCompat(ReadOnlySpan<byte> d)
        {
            try
            {
                if (d.Length < 0x40 || d[0] != (byte)'M' || d[1] != (byte)'Z') return false;
                int pe = BinaryPrimitives.ReadInt32LittleEndian(d.Slice(0x3C));
                if (pe < 0 || pe + 24 > d.Length || BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(pe)) != 0x00004550) return false;
                int sections = BinaryPrimitives.ReadUInt16LittleEndian(d.Slice(pe + 6));
                int optSize = BinaryPrimitives.ReadUInt16LittleEndian(d.Slice(pe + 20));
                int opt = pe + 24;
                ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(d.Slice(opt));
                int dataDirs = opt + (magic == 0x20B ? 112 : 96);
                int debugDir = dataDirs + 6 * 8;
                if (debugDir + 8 > d.Length) return false;
                uint debugRva = BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(debugDir));
                uint debugSize = BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(debugDir + 4));
                if (debugRva == 0 || debugSize == 0) return false;
                int sectionTable = opt + optSize;

                int debugOffset = RvaToOffset(d, sectionTable, sections, debugRva);
                if (debugOffset < 0) return false;
                for (int i = 0; i < debugSize / 28; i++)
                {
                    int entry = debugOffset + i * 28;
                    if (entry + 28 > d.Length) return false;
                    uint type = BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(entry + 12));
                    if (type != DebugTypeExDllCharacteristics) continue;
                    int dataPtr = BinaryPrimitives.ReadInt32LittleEndian(d.Slice(entry + 24));
                    if (dataPtr < 0 || dataPtr + 4 > d.Length) return false;
                    return (BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(dataPtr)) & CetCompatBit) != 0;
                }
                return false;
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }
        }

        private static int RvaToOffset(ReadOnlySpan<byte> d, int sectionTable, int sections, uint rva)
        {
            for (int i = 0; i < sections; i++)
            {
                int s = sectionTable + i * 40;
                if (s + 40 > d.Length) return -1;
                uint virtualSize = BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(s + 8));
                uint virtualAddress = BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(s + 12));
                uint rawSize = BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(s + 16));
                uint rawPointer = BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(s + 20));
                if (rva >= virtualAddress && rva < virtualAddress + Math.Max(virtualSize, rawSize))
                    return (int)(rva - virtualAddress + rawPointer);
            }
            return -1;
        }
    }
}
