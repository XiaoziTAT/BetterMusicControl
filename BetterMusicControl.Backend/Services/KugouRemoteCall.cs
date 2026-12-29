using System.Runtime.InteropServices;

namespace BetterMusicControl.Services;

/// <summary>
/// One-shot remote call into KuGou's own kgplayer seek method. This mirrors
/// the verified call sequence from Baka-Sky/Kugou-Music-TimeLine (MIT): a
/// small temporary stub invokes method +0x50 on the existing audio engine
/// object, waits briefly so asynchronous seek work finishes, and returns.
/// Nothing is persisted or hooked in the target process.
/// </summary>
internal static class KugouRemoteCall
{
    private const uint MemCommitReserve = 0x3000;
    private const uint MemRelease = 0x8000;
    private const uint PageExecuteReadWrite = 0x40;
    private const int AudioSeekMethodSlot = 0x50;
    private const int SeekSingletonPlayerOffset = 0x18;
    private static readonly object RemoteSeekGate = new();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(nint process, nint address, byte[] buffer, nuint size, out nuint read);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint VirtualAllocEx(nint process, nint address, nuint size, uint allocationType, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(nint process, nint address, nuint size, uint freeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(
        nint process, nint address, byte[] buffer, nuint size, out nuint written);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FlushInstructionCache(nint process, nint baseAddress, nuint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateRemoteThread(
        nint process,
        nint attributes,
        nuint stackSize,
        nint startAddress,
        nint parameter,
        uint flags,
        out uint threadId);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(nint handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeThread(nint thread, out uint exitCode);

    public static bool TrySeek(
        int processId,
        long kugouBaseAddress,
        long audioBaseAddress,
        int audioModuleSize,
        KugouPlayerModuleLayout layout,
        long targetTicks)
    {
        var seekRootRva = layout.SeekRootRva;
        if (processId <= 0
            || kugouBaseAddress <= 0
            || audioBaseAddress <= 0
            || audioModuleSize <= AudioSeekMethodSlot + sizeof(long)
            || seekRootRva <= 0)
        {
            return false;
        }

        lock (RemoteSeekGate)
        {
            var process = OpenProcess(
                NativeProcessMemory.ProcessVmRead
                | NativeProcessMemory.ProcessQueryInformation
                | NativeProcessMemory.ProcessVmWrite
                | NativeProcessMemory.ProcessVmOperation
                | NativeProcessMemory.ProcessCreateThread,
                false,
                processId);
            if (process == nint.Zero)
            {
                return false;
            }

            nint remote = nint.Zero;
            nint thread = nint.Zero;
            var threadFinished = false;
            try
            {
                // Re-verify kugou.dll PE header on this exact writable handle to defeat PID-reuse TOCTOU.
                var header = new byte[4096];
                if (!ReadProcessMemory(process, (nint)kugouBaseAddress, header, (nuint)header.Length, out var headerRead)
                    || headerRead != (nuint)header.Length
                    || !layout.MatchesLoadedHeader(header))
                {
                    return false;
                }

                var maxVtableAddress = audioBaseAddress + audioModuleSize - (AudioSeekMethodSlot + sizeof(long));
                if (!TryReadPointer(process, kugouBaseAddress + seekRootRva, out var service)
                    || service <= 0x10000
                    || !TryReadPointer(process, service + SeekSingletonPlayerOffset, out var audioEngine)
                    || audioEngine <= 0x10000
                    || !TryReadPointer(process, audioEngine, out var vtable)
                    || vtable < audioBaseAddress
                    || vtable > maxVtableAddress
                    || !TryReadPointer(process, vtable + AudioSeekMethodSlot, out var method)
                    || method < audioBaseAddress
                    || method >= audioBaseAddress + audioModuleSize)
                {
                    return false;
                }

                var stub = BuildStub(audioEngine, targetTicks, method);
                remote = VirtualAllocEx(
                    process, nint.Zero, (nuint)stub.Length, MemCommitReserve, PageExecuteReadWrite);
                if (remote == nint.Zero)
                {
                    return false;
                }

                if (!WriteProcessMemory(process, remote, stub, (nuint)stub.Length, out var written)
                    || written != (nuint)stub.Length)
                {
                    return false;
                }

                FlushInstructionCache(process, remote, (nuint)stub.Length);

                thread = CreateRemoteThread(process, nint.Zero, nuint.Zero, remote, nint.Zero, 0, out _);
                if (thread == nint.Zero)
                {
                    return false;
                }

                threadFinished = WaitForSingleObject(thread, 6000) == 0;
                if (!threadFinished)
                {
                    return false;
                }

                return GetExitCodeThread(thread, out var exitCode) && exitCode == 0;
            }
            finally
            {
                if (thread != nint.Zero)
                {
                    CloseHandle(thread);
                }

                // Never free executable stub memory if the remote thread timed out
                // and may still be executing inside it; freeing it would crash KuGou.
                if (remote != nint.Zero && (thread == nint.Zero || threadFinished))
                {
                    VirtualFreeEx(process, remote, nuint.Zero, MemRelease);
                }

                CloseHandle(process);
            }
        }
    }

    private static bool TryReadPointer(nint process, long address, out long value)
    {
        var buffer = new byte[sizeof(long)];
        if (ReadProcessMemory(process, (nint)address, buffer, (nuint)buffer.Length, out var read)
            && read == (nuint)buffer.Length)
        {
            value = BitConverter.ToInt64(buffer, 0);
            return true;
        }

        value = 0;
        return false;
    }

    private static byte[] BuildStub(long audioEngine, long targetTicks, long seekMethod)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        // sub rsp,28h
        writer.Write([0x48, 0x83, 0xEC, 0x28]);
        // mov rcx,audioEngine
        writer.Write((byte)0x48);
        writer.Write((byte)0xB9);
        writer.Write(audioEngine);
        // mov rdx,targetTicks
        writer.Write((byte)0x48);
        writer.Write((byte)0xBA);
        writer.Write(targetTicks);
        // mov rax,seekMethod
        writer.Write((byte)0x48);
        writer.Write((byte)0xB8);
        writer.Write(seekMethod);
        // call rax
        writer.Write([0xFF, 0xD0]);
        // mov rcx,08000000h ; dec rcx ; jnz short back
        writer.Write((byte)0x48);
        writer.Write((byte)0xB9);
        writer.Write(0x08000000L);
        writer.Write([0x48, 0xFF, 0xC9, 0x75, 0xFB]);
        // add rsp,28h ; xor eax,eax ; ret
        writer.Write([0x48, 0x83, 0xC4, 0x28, 0x31, 0xC0, 0xC3]);
        return stream.ToArray();
    }
}
