// ════════════════════════════════════════════════════════════════════════════
// ServiceProcessSnapshot.cs  ·  Which processes host a running Windows service
// ════════════════════════════════════════════════════════════════════════════
//
// The engine's "Windows service" skip rule used to ask WMI about every process on
// every tick (SELECT Name FROM Win32_Service WHERE ProcessId = N). One query cost
// ~46 ms on the dev laptop and a tick looks at ~90 processes, so each check spent
// seconds in WMI and kept WmiPrvSE busy. The Service Control Manager hands back
// every running service with its process ID in one call (about a millisecond), so
// the engine now reads that once and looks processes up in it.
//
// RELATED FILES
//   Services/TaskSleepService.SkipRules.cs — the skip rule that uses it
// ════════════════════════════════════════════════════════════════════════════

using System.Runtime.InteropServices;

namespace Systema.Core;

internal static class ServiceProcessSnapshot
{
    private const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004;
    private const int  SC_ENUM_PROCESS_INFO         = 0;
    private const uint SERVICE_WIN32                = 0x00000030;   // own-process + shared-process services
    private const uint SERVICE_ACTIVE               = 0x00000001;   // running, starting, stopping, paused...
    private const int  ERROR_MORE_DATA              = 234;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumServicesStatusExW(IntPtr scManager, int infoLevel, uint serviceType,
        uint serviceState, IntPtr services, uint bufferSize, out uint bytesNeeded, out uint servicesReturned,
        ref uint resumeHandle, string? groupName);

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ENUM_SERVICE_STATUS_PROCESSW
    {
        public IntPtr                 lpServiceName;   // points into the same buffer
        public IntPtr                 lpDisplayName;
        public SERVICE_STATUS_PROCESS ServiceStatusProcess;
    }

    /// <summary>
    /// Every process that hosts a running service, mapped to the first service name found in it
    /// (a shared svchost hosts several). Null when the Service Control Manager can't be read, so
    /// a caller can tell "no services" from "couldn't ask". Never throws.
    /// </summary>
    internal static Dictionary<int, string>? Read()
    {
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_ENUMERATE_SERVICE);
        if (scm == IntPtr.Zero) return null;

        uint   size   = 64 * 1024;
        IntPtr buffer = IntPtr.Zero;
        try
        {
            buffer = Marshal.AllocHGlobal((int)size);
            var  result    = new Dictionary<int, string>();
            int  entrySize = Marshal.SizeOf<ENUM_SERVICE_STATUS_PROCESSW>();
            uint resume    = 0;

            for (int round = 0; round < 64; round++)   // a few rounds at most; the cap only guards a bad resume handle
            {
                bool ok  = EnumServicesStatusExW(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32, SERVICE_ACTIVE,
                                                 buffer, size, out uint needed, out uint returned, ref resume, null);
                int  err = ok ? 0 : Marshal.GetLastWin32Error();
                if (!ok && err != ERROR_MORE_DATA) return null;

                for (int i = 0; i < returned; i++)
                {
                    var entry = Marshal.PtrToStructure<ENUM_SERVICE_STATUS_PROCESSW>(buffer + i * entrySize);
                    int pid   = (int)entry.ServiceStatusProcess.dwProcessId;
                    if (pid != 0 && !result.ContainsKey(pid))
                        result[pid] = Marshal.PtrToStringUni(entry.lpServiceName) ?? "";
                }

                if (ok) return result;

                // More to come from `resume`. Grow first if the next entry didn't fit at all.
                if (needed > size)
                {
                    Marshal.FreeHGlobal(buffer);
                    buffer = IntPtr.Zero;
                    size   = needed;
                    buffer = Marshal.AllocHGlobal((int)size);
                }
            }
            return result;
        }
        catch { return null; }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            CloseServiceHandle(scm);
        }
    }
}
