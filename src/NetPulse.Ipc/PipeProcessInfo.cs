using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NetPulse.Ipc;

/// <summary>Identifies the process on the other end of a named pipe (PRD §7).</summary>
public static partial class PipeProcessInfo
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    public static int GetClientProcessId(NamedPipeServerStream server)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (!GetNamedPipeClientProcessId(server.SafePipeHandle, out uint pid))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return checked((int)pid);
    }

    public static int GetServerProcessId(NamedPipeClientStream client)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out uint pid))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return checked((int)pid);
    }

    /// <summary>Full image path of a process, or null if it can't be queried (exited, access denied).</summary>
    public static unsafe string? TryGetProcessImagePath(int processId)
    {
        using var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (handle.IsInvalid) return null;

        var buffer = new char[32768]; // long-path maximum
        uint size = (uint)buffer.Length;
        fixed (char* p = buffer)
        {
            return QueryFullProcessImageName(handle, 0, p, ref size) ? new string(p, 0, (int)size) : null;
        }
    }

    public static bool PathsEqual(string? a, string? b) =>
        a is not null && b is not null
        && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, char* exeName, ref uint size);
}
