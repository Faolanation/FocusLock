using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace FocusLock;

internal static class Win
{
    internal delegate bool EnumProc(nint hwnd, nint data);
    internal delegate void EventProc(nint hook, uint evt, nint hwnd, int obj, int child, uint thread, uint time);
    [DllImport("user32")] internal static extern bool EnumWindows(EnumProc callback, nint data);
    [DllImport("user32")] internal static extern bool EnumChildWindows(nint parent, EnumProc callback, nint data);
    [DllImport("user32")] internal static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32")] internal static extern bool IsWindow(nint hwnd);
    [DllImport("user32")] internal static extern bool IsIconic(nint hwnd);
    [DllImport("user32")] internal static extern bool ShowWindowAsync(nint hwnd, int command);
    [DllImport("user32")] internal static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32")] internal static extern nint GetForegroundWindow();
    [DllImport("user32")] internal static extern nint GetShellWindow();
    [DllImport("user32")] internal static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32")] internal static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32")] internal static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32", CharSet = CharSet.Unicode)] internal static extern int GetClassName(nint hwnd, StringBuilder text, int length);
    [DllImport("user32", CharSet = CharSet.Unicode)] internal static extern int GetWindowText(nint hwnd, StringBuilder text, int length);
    [DllImport("user32", CharSet = CharSet.Unicode)] internal static extern nint GetProp(nint hwnd, string key);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern bool SetProp(nint hwnd, string key, nint value);
    [DllImport("user32", CharSet = CharSet.Unicode)] internal static extern nint RemoveProp(nint hwnd, string key);
    [DllImport("user32", SetLastError = true)] internal static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32")] internal static extern nint SetWinEventHook(uint min, uint max, nint module, EventProc handler, uint pid, uint thread, uint flags);
    [DllImport("user32")] internal static extern bool UnhookWinEvent(nint hook);
    [DllImport("dwmapi")] internal static extern int DwmGetWindowAttribute(nint hwnd, uint attr, out int value, int size);
    [DllImport("kernel32", SetLastError = true)] internal static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] internal static extern bool QueryFullProcessImageName(nint process, uint flags, StringBuilder path, ref int length);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] internal static extern int GetApplicationUserModelId(nint process, ref uint length, StringBuilder? id);
    [DllImport("kernel32")] internal static extern bool CloseHandle(nint handle);
    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackageFamilyName(nint process, ref uint length, StringBuilder family);

    internal static uint Pid(nint hwnd) { GetWindowThreadProcessId(hwnd, out var pid); return pid; }
    internal static string Class(nint hwnd) { var text = new StringBuilder(256); GetClassName(hwnd, text, text.Capacity); return text.ToString(); }
    internal static string Title(nint hwnd) { var text = new StringBuilder(512); GetWindowText(hwnd, text, text.Capacity); return text.ToString(); }

    internal static string Image(uint pid)
    {
        var process = OpenProcess(0x1000, false, pid);
        if (process == 0) return "";
        try
        {
            var text = new StringBuilder(2048);
            int length = text.Capacity;
            return QueryFullProcessImageName(process, 0, text, ref length) ? text.ToString() : "";
        }
        finally { CloseHandle(process); }
    }

    internal static string? AppId(uint pid)
    {
        var process = OpenProcess(0x1000, false, pid);
        if (process == 0) return null;
        try
        {
            uint length = 0;
            GetApplicationUserModelId(process, ref length, null);
            if (length is 0 or > 2048) return null;
            var text = new StringBuilder((int)length);
            return GetApplicationUserModelId(process, ref length, text) == 0 ? text.ToString() : null;
        }
        finally { CloseHandle(process); }
    }

    internal static bool HasPackageFamily(uint pid, string expected)
    {
        var process = OpenProcess(0x1000, false, pid);
        if (process == 0) return false;
        try
        {
            var family = new StringBuilder(expected.Length + 1);
            uint length = (uint)family.Capacity;
            return GetPackageFamilyName(process, ref length, family) == 0 &&
                family.ToString().Equals(expected, StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseHandle(process); }
    }

    // Only toggle visibility. Preserving placement also preserves an app's minimized/maximized state.
    internal static bool Visible(nint hwnd, bool show) => SetWindowPos(hwnd, 0, 0, 0, 0, 0,
        0x0001u | 0x0002u | 0x0004u | 0x0010u | 0x0200u | 0x4000u | (show ? 0x0040u : 0x0080u));
}

internal sealed record Surface(nint Handle, uint OwnerPid, uint AppPid, string Path, string Class);
public sealed record AppChoice(AllowedApp App, string Caption);

internal sealed class DesktopWindows
{
    private static readonly string WindowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\";
    private static readonly HashSet<string> CaptureImages = new(StringComparer.OrdinalIgnoreCase)
        { "SnippingTool.exe", "ScreenSketch.exe", "ScreenClippingHost.exe" };
    private static readonly HashSet<string> LegacyCapturePaths = new(StringComparer.OrdinalIgnoreCase)
    {
        Path.Combine(Environment.SystemDirectory, "SnippingTool.exe"),
        Path.Combine(WindowsDir, @"SystemApps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\ScreenClippingHost.exe"),
        Path.Combine(WindowsDir, @"SystemApps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\ScreenClipping\ScreenClippingHost.exe")
    };
    private static readonly HashSet<string> SystemSurfaces = new(StringComparer.OrdinalIgnoreCase)
    { "taskmgr.exe", "sihost.exe", "shellexperiencehost.exe", "shellhost.exe", "startmenuexperiencehost.exe",
      "textinputhost.exe", "inputapp.exe", "ctfmon.exe", "winlogon.exe", "logonui.exe", "lockapp.exe",
      "credentialuibroker.exe", "consent.exe", "osk.exe", "tabtip.exe", "magnify.exe", "narrator.exe",
      "dwm.exe", "csrss.exe" };
    private static readonly HashSet<string> ExplorerShellClasses = new(StringComparer.Ordinal)
    { "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "NotifyIconOverflowWindow",
      "TopLevelWindowForOverflowXamlIsland", "MultitaskingViewFrame", "TaskSwitcherWnd", "XamlExplorerHostIslandWindow",
      "Windows.UI.Core.CoreWindow", "#32768", "tooltips_class32" };
    private readonly HashSet<uint> ownPids;
    public DesktopWindows(params int[] own) => ownPids = own.Select(p => (uint)p).ToHashSet();

    internal static bool IsSystemCapture(string path, uint pid) =>
        CaptureImages.Contains(Path.GetFileName(path)) &&
        (LegacyCapturePaths.Contains(path) || Win.HasPackageFamily(pid, "Microsoft.ScreenSketch_8wekyb3d8bbwe"));

    public List<Surface> Visible(IEnumerable<nint>? only = null)
    {
        var handles = new List<nint>();
        if (only == null) Win.EnumWindows((h, _) => { handles.Add(h); return true; }, 0);
        else handles.AddRange(only.Distinct());
        var paths = new Dictionary<uint, string>();
        HashSet<uint>? lgServiceProcesses = null;
        string Image(uint pid) => paths.TryGetValue(pid, out var path) ? path : paths[pid] = Win.Image(pid);
        var surfaces = new List<Surface>();
        foreach (var h in handles)
        {
            if (!Win.IsWindowVisible(h) || Win.GetAncestor(h, 2) != h || h == Win.GetShellWindow()) continue;
            if (Win.DwmGetWindowAttribute(h, 14, out var cloaked, sizeof(int)) == 0 && cloaked != 0) continue;
            var owner = Win.Pid(h);
            if (owner <= 4 || ownPids.Contains(owner)) continue;
            string path = Image(owner), cls = Win.Class(h);
            string name = Path.GetFileName(path);
            if (path.StartsWith(WindowsDir, StringComparison.OrdinalIgnoreCase))
            {
                if (SystemSurfaces.Contains(name)) continue;
                if (name.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase) && ExplorerShellClasses.Contains(cls)) continue;
            }
            if (cls is "IME" or "MSCTFIME UI" or "SysShadow") continue;
            uint app = owner;
            if (name.Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
            {
                Win.EnumChildWindows(h, (child, _) =>
                {
                    uint childPid = Win.Pid(child);
                    if (childPid == owner || Win.Class(child) != "Windows.UI.Core.CoreWindow") return true;
                    app = childPid;
                    return false;
                }, 0);
                path = Image(app);
            }
            // The selection surface and toolbar are separate windows owned by the Windows capture app.
            if (IsSystemCapture(path, app) || LgDisplayRuntime.Preserve(path, app, ref lgServiceProcesses)) continue;
            surfaces.Add(new Surface(h, owner, app, path, cls));
        }
        return surfaces;
    }

    public List<AppChoice> Choices()
    {
        var choices = new List<AppChoice>();
        foreach (var group in Visible().Where(s => s.Path.Length > 0 && !AppRules.IsBrowser(s.Path))
                     .GroupBy(s => s.Path, StringComparer.OrdinalIgnoreCase))
        {
            string title = group.Select(s => Win.Title(s.Handle)).FirstOrDefault(s => s.Trim().Length > 0) ?? "";
            if (title.Length == 0) continue;
            try
            {
                var name = FileVersionInfo.GetVersionInfo(group.Key).FileDescription;
                var app = AppRules.FromPath(group.Key, name, Win.AppId(group.First().AppPid));
                choices.Add(new AppChoice(app, title));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or Win32Exception) { }
        }
        return choices.OrderBy(c => c.App.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public void Open(AllowedApp app)
    {
        var existing = Visible().FirstOrDefault(s => app.Path.Equals(s.Path, StringComparison.OrdinalIgnoreCase) && Win.Title(s.Handle).Length > 0);
        if (existing != null)
        {
            if (Win.IsIconic(existing.Handle)) Win.ShowWindowAsync(existing.Handle, 9);
            Win.SetForegroundWindow(existing.Handle);
            return;
        }
        if (!string.IsNullOrWhiteSpace(app.AppId))
        {
            Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = false, ArgumentList = { @"shell:AppsFolder\" + app.AppId } });
            return;
        }
        Process.Start(new ProcessStartInfo(app.Path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(app.Path)! });
    }
}
