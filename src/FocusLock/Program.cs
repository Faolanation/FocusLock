using System.Diagnostics;
using System.Windows;

namespace FocusLock;

internal static class Program
{
    internal static readonly string InstanceName = @"Local\FocusLock." + System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.FirstOrDefault() == ChromeNative.Origin) return ChromeNative.Run(args).GetAwaiter().GetResult();
            var store = Store.ForUser();
            if (args is ["--install-chrome-host"]) { ChromeNative.Install(store, Environment.ProcessPath!); return 0; }
            if (args.Length == 4 && args[0] == "--guard" && Guid.TryParseExact(args[1], "N", out var id)
                && int.TryParse(args[2], out int pid) && long.TryParse(args[3], out long ticks))
                return Guard.Run(store, id, pid, ticks);
            using var single = new Mutex(false, InstanceName);
            if (!Guard.Enter(single, 0))
            {
                using var again = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceName + ".activate");
                again.Set();
                return 0;
            }
            try
            {
                Guard.Recover(store);
                var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("Theme.xaml", UriKind.Relative) });
                return app.Run(new MainWindow(store));
            }
            finally { single.ReleaseMutex(); }
        }
        catch (Exception e)
        {
            if (args.FirstOrDefault() != "--guard")
                MessageBox.Show(e.Message, "FocusLock 无法启动", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }
}
