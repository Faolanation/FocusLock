using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace FocusLock;

public partial class CompletionNotice : Window
{
    private readonly DispatcherTimer dismiss = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly nint monitor;

    internal CompletionNotice(FocusSession session, Action? chooseRest = null) : this(
        session.Kind == SessionKind.Focus ? "专注完成" : "休息结束", $"{session.Minutes} 分钟  ·  {session.Deadline.ToLocalTime():HH:mm} 结束")
    {
        if (session.Kind == SessionKind.Focus && chooseRest != null)
        {
            ChooseRest.Visibility = Visibility.Visible;
            ChooseRest.Click += (_, _) => { Close(); chooseRest(); };
        }
    }

    internal CompletionNotice(string heading, string detail)
    {
        InitializeComponent();
        Title = heading + " · FocusLock";
        NoticeHeading.Text = heading;
        SessionTime.Text = detail;
        var foreground = Win.GetForegroundWindow();
        monitor = foreground != 0 ? MonitorFromWindow(foreground, 2) :
            GetCursorPos(out var cursor) ? MonitorFromPoint(cursor, 2) : MonitorFromWindow(0, 1);
        SourceInitialized += (_, _) => ((HwndSource)PresentationSource.FromVisual(this)).AddHook(KeepFocus);
        Loaded += (_, _) => { Place(); dismiss.Start(); };
        SizeChanged += (_, _) => Place();
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, Place);
        dismiss.Tick += (_, _) => Close();
        Closed += (_, _) => dismiss.Stop();
    }

    internal void Announce()
    {
        Show();
        MessageBeep(0x40); // Windows information sound, using the user's sound scheme.
    }

    private void Place()
    {
        if (!IsLoaded) return;
        nint handle = new WindowInteropHelper(this).Handle;
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info) && !GetMonitorInfo(MonitorFromWindow(handle, 1), ref info)) return;
        if (!GetWindowRect(handle, out var bounds)) return;
        int inset = (int)Math.Round(16 * GetDpiForWindow(handle) / 96.0);
        int x = Math.Max(info.Work.Left, info.Work.Right - inset - (bounds.Right - bounds.Left));
        int y = Math.Max(info.Work.Top, info.Work.Bottom - inset - (bounds.Bottom - bounds.Top));
        if (x != bounds.Left || y != bounds.Top) Win.SetWindowPos(handle, 0, x, y, 0, 0, 0x0001 | 0x0004 | 0x0010);
    }

    private static nint KeepFocus(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != 0x0021) return 0; // WM_MOUSEACTIVATE
        handled = true;
        return 3; // MA_NOACTIVATE: clicking dismiss does not interrupt the foreground app.
    }

    private void Dismiss(object sender, RoutedEventArgs e) => Close();

    [StructLayout(LayoutKind.Sequential)] private struct PixelPoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct PixelRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public uint Size; public PixelRect Bounds, Work; public uint Flags; }
    [DllImport("user32")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32")] private static extern nint MonitorFromPoint(PixelPoint point, uint flags);
    [DllImport("user32")] private static extern bool GetCursorPos(out PixelPoint point);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32")] private static extern bool GetWindowRect(nint window, out PixelRect bounds);
    [DllImport("user32")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32")] private static extern bool MessageBeep(uint type);
}
