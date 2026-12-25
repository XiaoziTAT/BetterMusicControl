using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BetterMusicControl.Services;

/// <summary>
/// Small, read-mostly wrappers around the Win32 process-memory APIs used by
/// the QQ Music and KuGou native readers. Handles are opened per operation and
/// closed by <see cref="SafeProcessHandle"/>; no code is left in the target
/// process after a call returns.
/// </summary>
internal static class NativeProcessMemory
{
    internal const uint ProcessVmRead = 0x0010;
    internal const uint ProcessQueryInformation = 0x0400;
    internal const uint ProcessVmWrite = 0x0020;
    internal const uint ProcessVmOperation = 0x0008;
    internal const uint ProcessCreateThread = 0x0002;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern unsafe bool ReadProcessMemory(
        SafeProcessHandle process,
        nint baseAddress,
        byte* buffer,
        nuint size,
        out nuint bytesRead);

    internal static SafeProcessHandle OpenRead(int processId) =>
        OpenProcess(ProcessVmRead | ProcessQueryInformation, false, processId);

    internal static unsafe bool TryRead(SafeProcessHandle process, long address, Span<byte> buffer)
    {
        if (process.IsInvalid || address <= 0 || buffer.IsEmpty)
        {
            return false;
        }

        fixed (byte* pointer = buffer)
        {
            return ReadProcessMemory(
                       process,
                       (nint)address,
                       pointer,
                       (nuint)buffer.Length,
                       out var read)
                   && read == (nuint)buffer.Length;
        }
    }
}
