// ════════════════════════════════════════════════════════════════════════════
// TokenPrivileges.cs  ·  Switching on a privilege Systema already holds
// ════════════════════════════════════════════════════════════════════════════
//
// An administrator's token holds privileges like "Increase scheduling priority"
// (SeIncreaseBasePriorityPrivilege) switched OFF until a program asks for them. Some calls are
// refused without them: I/O priority High fails with 0xC0000061 (privilege not held), tested on
// the dev PC. So Launch Boost's "I/O High" never took, and "Raise game priority" needs it too.
// Asking only switches on what the token already has; it can't grant anything new.
// ════════════════════════════════════════════════════════════════════════════

using System.Runtime.InteropServices;

namespace Systema.Core;

internal static class TokenPrivileges
{
    /// <summary>Switches on one named privilege in Systema's own token. True when it took.</summary>
    public static bool Enable(string privilegeName)
    {
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out IntPtr token))
                return false;
            try
            {
                if (!LookupPrivilegeValue(null, privilegeName, out LUID luid)) return false;
                var tp = new TOKEN_PRIVILEGES { Count = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
                AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
                // It returns true even when the privilege isn't held; the last error says (1300 = not all assigned).
                return Marshal.GetLastWin32Error() == 0;
            }
            finally { CloseHandle(token); }
        }
        catch { return false; }
    }

    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020, TOKEN_QUERY = 0x0008, SE_PRIVILEGE_ENABLED = 0x0002;

    [StructLayout(LayoutKind.Sequential)] private struct LUID { public uint LowPart; public int HighPart; }
    [StructLayout(LayoutKind.Sequential)] private struct TOKEN_PRIVILEGES { public uint Count; public LUID Luid; public uint Attributes; }

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out LUID luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES newState, uint length, IntPtr previous, IntPtr returned);
}
