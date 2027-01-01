using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Manager.Core.Mods;
using Microsoft.Win32.SafeHandles;

namespace Manager.Core.Headless;

/// <summary>
/// Links that any user of Windows may make: hard links for files and junctions for folders. Symbolic links would need
/// an administrator. Both only work on NTFS, and hard links only on one drive.
/// </summary>
internal static class SharedLinks
{
    private const uint Write = 0x40000000, ShareAll = 7, OpenExisting = 3, OpenFolderAndLink = 0x02000000 | 0x00200000;
    private const uint SetReparsePoint = 0x000900A4, JunctionTag = 0xA0000003;

    public static void File(string path, string target)
    {
        if (!LinkSafeFiles.TryHardLink(path, target)) throw Failed(path);
    }

    public static void Folder(string path, string target)
    {
        Directory.CreateDirectory(path);
        using var folder = CreateFile(path, Write, ShareAll, 0, OpenExisting, OpenFolderAndLink, 0);
        if (folder.IsInvalid) throw Failed(path);
        var data = Junction(Path.GetFullPath(target));
        if (!DeviceIoControl(folder, SetReparsePoint, data, data.Length, 0, 0, out _, 0)) throw Failed(path);
    }

    /// <summary>REPARSE_DATA_BUFFER for a mount point: a head, then the real path and the one that is shown.</summary>
    private static byte[] Junction(string target)
    {
        var (real, shown) = (Encoding.Unicode.GetBytes(@"\??\" + target), Encoding.Unicode.GetBytes(target));
        var data = new byte[16 + real.Length + 2 + shown.Length + 2];
        BinaryPrimitives.WriteUInt32LittleEndian(data, JunctionTag);
        Short(4, data.Length - 8);
        Short(8, 0);
        Short(10, real.Length);
        Short(12, real.Length + 2);
        Short(14, shown.Length);
        real.CopyTo(data, 16);
        shown.CopyTo(data, 16 + real.Length + 2);
        return data;

        void Short(int at, int value) => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(at), checked((ushort)value));
    }

    private static IOException Failed(string path)
    {
        var error = new Win32Exception(Marshal.GetLastPInvokeError());
        return new IOException($"The link {path} could not be made: {error.Message}", error);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint mode, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle file, uint code, byte[] input, int inputSize, nint output, int outputSize, out int returned, nint overlapped);
}
