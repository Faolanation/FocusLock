using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace FocusLock;

internal static class LgDisplayRuntime
{
    private static readonly string[] SwitchFiles =
    [
        "LG Switch.exe", "SmartMonitorControlService.exe", "LGSwitchControlService.exe", "LGSwitchApplicationManager.exe",
        "ScreenSplitterHook64App.exe", "SwitchScreenSplitterHook64App.exe", "OpacityWnd.exe"
    ];
    private static readonly string[] CalibrationFiles = ["LGCalibratorScheduler.exe", "LGCalibrationSchedulerHelper.exe"];
    private static readonly (string Name, string Image, string[] Group)[] Services =
    [
        ("LG Smart Monitor Control Service", "SmartMonitorControlService.exe", SwitchFiles),
        ("LG Switch Control Service", "LGSwitchControlService.exe", SwitchFiles),
        ("LG Calibration Studio Service", "LGCalibratorScheduler.exe", CalibrationFiles)
    ];
    private static readonly HashSet<string> Modules = SwitchFiles.Concat(CalibrationFiles).ToHashSet(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> InstalledPaths = FindPaths();

    private static HashSet<string> FindPaths()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string directory, string[] names)
        {
            foreach (string name in names) paths.Add(Path.Combine(directory, name));
        }
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles })
        {
            var root = Environment.GetFolderPath(folder);
            if (root.Length == 0) continue;
            Add(Path.Combine(root, "LG Electronics", "LG Switch", "bin"), SwitchFiles);
            Add(Path.Combine(root, "LG Electronics", "LG Calibration Studio", "bin"), CalibrationFiles);
        }
        // The service registration also locates a vendor installation on another drive.
        foreach (var service in Services)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + service.Name);
                if (key?.GetValue("ImagePath") is not string value) continue;
                string command = Environment.ExpandEnvironmentVariables(value).Trim().TrimStart('"');
                int at = command.IndexOf("\\" + service.Image, StringComparison.OrdinalIgnoreCase);
                if (at < 0) continue;
                int end = at + service.Image.Length + 1;
                if (end < command.Length && command[end] != '"' && !char.IsWhiteSpace(command[end])) continue;
                string file = command[..end];
                if (Path.IsPathFullyQualified(file) && Path.GetDirectoryName(file) is {} directory) Add(directory, service.Group);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return paths;
    }

    public static bool Preserve(string path, uint pid, ref HashSet<uint>? serviceProcesses)
    {
        if (path.Length != 0) return InstalledPaths.Contains(path);
        // Standard users cannot query the image path of certain SYSTEM-owned LG windows.
        // Verify their service PID or parent chain against the OS process table instead.
        serviceProcesses ??= ReadServiceProcesses();
        return serviceProcesses.Contains(pid);
    }

    internal readonly record struct ProcessRow(uint Id, uint ParentId, string Image);

    internal static HashSet<uint> ServiceFamily(IReadOnlyDictionary<uint, string> roots, IEnumerable<ProcessRow> processes)
    {
        var rows = processes.Where(p => Modules.Contains(p.Image)).ToArray();
        var family = rows.Where(p => roots.TryGetValue(p.Id, out var expected) && expected.Equals(p.Image, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Id).ToHashSet();
        int lastCount;
        do
        {
            lastCount = family.Count;
            foreach (var row in rows)
                if (family.Contains(row.ParentId)) family.Add(row.Id);
        } while (family.Count != lastCount);
        return family;
    }

    private static HashSet<uint> ReadServiceProcesses()
    {
        var roots = new Dictionary<uint, string>();
        var manager = OpenSCManager(null, null, 1); // SC_MANAGER_CONNECT
        if (manager == 0) return [];
        try
        {
            foreach (var (name, image, _) in Services)
            {
                var service = OpenService(manager, name, 4); // SERVICE_QUERY_STATUS
                if (service == 0) continue;
                try
                {
                    if (QueryServiceStatusEx(service, 0, out var status, Marshal.SizeOf<ServiceStatus>(), out _) && status.Pid != 0)
                        roots[status.Pid] = image;
                }
                finally { CloseServiceHandle(service); }
            }
        }
        finally { CloseServiceHandle(manager); }
        if (roots.Count == 0) return [];

        var snapshot = CreateToolhelp32Snapshot(2, 0); // TH32CS_SNAPPROCESS
        if (snapshot == -1) return [];
        try
        {
            var row = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            if (!Process32First(snapshot, ref row)) return [];
            var candidates = new List<ProcessRow>();
            do
            {
                if (Modules.Contains(row.Image)) candidates.Add(new(row.Pid, row.ParentPid, row.Image));
            } while (Process32Next(snapshot, ref row));
            return ServiceFamily(roots, candidates);
        }
        finally { Win.CloseHandle(snapshot); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint Type, State, Controls, ExitCode, ServiceExitCode, CheckPoint, WaitHint, Pid, Flags;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, Pid;
        public nuint DefaultHeap;
        public uint ModuleId, Threads, ParentPid;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Image;
    }
    [DllImport("advapi32", CharSet = CharSet.Unicode)] private static extern nint OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32", CharSet = CharSet.Unicode)] private static extern nint OpenService(nint manager, string name, uint access);
    [DllImport("advapi32")] private static extern bool QueryServiceStatusEx(nint service, int level, out ServiceStatus status, int size, out int needed);
    [DllImport("advapi32")] private static extern bool CloseServiceHandle(nint handle);
    [DllImport("kernel32")] private static extern nint CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern bool Process32First(nint snapshot, ref ProcessEntry entry);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern bool Process32Next(nint snapshot, ref ProcessEntry entry);
}
