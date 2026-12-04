using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace FocusLock.Checks;

internal static class PrivateDesktop
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Startup
    {
        public uint cb; public string? reserved, desktop, title; public uint x, y, width, height, xChars, yChars, fill, flags;
        public ushort show, reserved2; public nint reservedPtr, input, output, error;
    }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInfo { public nint process, thread; public uint pid, tid; }
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateDesktop(string name, nint device, nint mode, uint flags, uint access, nint security);
    [DllImport("user32")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CreateProcess(string exe, StringBuilder command, nint pa, nint ta, bool inherit, uint flags, nint env, string? cwd, ref Startup startup, out ProcessInfo info);
    [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32")] private static extern uint WaitForSingleObject(nint handle, uint timeout);
    [DllImport("kernel32")] private static extern bool GetExitCodeProcess(nint handle, out int code);
    [DllImport("user32")] private static extern nint GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool GetUserObjectInformation(nint obj, int index, StringBuilder text, int bytes, out int needed);

    public static void Require()
    {
        var name = new StringBuilder(256);
        if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * 2, out _) ||
            !name.ToString().StartsWith("FocusLockTest_", StringComparison.Ordinal))
            throw new InvalidOperationException("Integration checks require a private, non-input test desktop.");
    }
    public static int Run(string exe, string arguments, int timeoutMs)
    {
        string name = "FocusLockTest_" + Guid.NewGuid().ToString("N");
        nint desktop = CreateDesktop(name, 0, 0, 0, 0x01FF, 0);
        if (desktop == 0) throw new Win32Exception();
        try
        {
            var startup = new Startup { cb = (uint)Marshal.SizeOf<Startup>(), desktop = @"WinSta0\" + name };
            if (!CreateProcess(exe, new StringBuilder("\"" + exe + "\" " + arguments), 0, 0, false, 0x08000000, 0, null, ref startup, out var info))
                throw new Win32Exception();
            try
            {
                if (WaitForSingleObject(info.process, (uint)timeoutMs) != 0) throw new TimeoutException("Private desktop check timed out.");
                if (!GetExitCodeProcess(info.process, out int code)) throw new Win32Exception();
                return code;
            }
            finally { Win.CloseHandle(info.thread); Win.CloseHandle(info.process); }
        }
        finally { CloseDesktop(desktop); }
    }
}
