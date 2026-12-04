using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace FocusLock.Checks;

internal static partial class Checks
{
    private const string RootKey = "FOCUSLOCK_CHECK_ROOT";
    private static string Root => Environment.GetEnvironmentVariable(RootKey) ?? throw new InvalidOperationException("Missing test workspace.");
    private static Store Data() => new(Path.Combine(Root, "state"));
    private static string Log => Path.Combine(Root, "checks.txt");
    private static void Ok(string text) => File.AppendAllText(Log, "PASS " + text + Environment.NewLine);
    private static void Expect(bool condition, string text) { if (!condition) throw new Exception(text); Ok(text); }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--installed-lg"]) return InstalledLg();
        if (args is ["--chrome-stream", var release]) return StreamingSuite(Path.GetFullPath(release));
        if (args is ["--native-lifetime", var host])
        {
            ChromeFixture.CheckWaitingHost(Path.GetFullPath(host), Path.Combine(Path.GetTempPath(), "FocusLock-native-" + Guid.NewGuid().ToString("N")));
            Console.WriteLine("PASS Chrome releases its native host after idle activity with the desktop app closed."); return 0;
        }
        if (args.Length == 0 || (args.Length == 2 && args[0] is "--packaged" or "--chrome-smoke"))
        {
            var root = Path.Combine(Path.GetTempPath(), "FocusLock-checks-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root); Environment.SetEnvironmentVariable(RootKey, root);
            Console.WriteLine(root);
            string command = args.Length == 0 ? "--suite" : (args[0] == "--chrome-smoke" ? "--release-smoke" : "--release-suite") + " \"" + Path.GetFullPath(args[1]) + "\"";
            int result = PrivateDesktop.Run(Environment.ProcessPath!, command, args.Length == 0 ? 140000 : 285000);
            Console.WriteLine(File.Exists(Log) ? File.ReadAllText(Log) : "No report");
            return result;
        }
        try
        {
            PrivateDesktop.Require();
            if (args[0] is "--release-suite" or "--release-smoke") { Published(args[1], args[0] == "--release-smoke"); return 0; }
            if (args[0] == "--guard") return Guard.Run(Data(), Guid.Parse(args[1]), int.Parse(args[2]), long.Parse(args[3]));
            if (args[0] == "--fixture") return Fixture(args[1], int.Parse(args[2]));
            if (args[0] == "--owner")
            {
                var s = Data().Get(Guid.Parse(args[1]));
                using var guard = Guard.Launch(s.Id);
                File.WriteAllText(Path.Combine(Root, "orphan-guard.pid"), guard.Id.ToString());
                using var exit = new EventWaitHandle(false, EventResetMode.ManualReset, Guard.Name(s.Id, "test-owner-exit"));
                exit.WaitOne(25000); return 0;
            }
            if (args[0] != "--suite") return 2;
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/FocusLock;component/Theme.xaml") });
            app.Dispatcher.BeginInvoke(() =>
            {
                try { Rules(); BreakRules(); DesktopAndUi(); app.Shutdown(0); }
                catch (Exception e) { File.AppendAllText(Log, e + Environment.NewLine); app.Shutdown(1); }
            });
            return app.Run();
        }
        catch (Exception e) { File.AppendAllText(Log, e.ToString() + Environment.NewLine); return 1; }
    }

    private static void Rules()
    {
        bool Permits(string rule, string target) => SiteRule.Allows([SiteRule.Parse(rule)], target);
        Expect(Permits("mcgill.ca", "https://mcgill.ca/learning") && Permits("mcgill.ca", "http://mcgill.ca/a"), "bare host and standard ports");
        Expect(!Permits("mcgill.ca", "https://x.mcgill.ca/") && !Permits("mcgill.ca", "https://mcgill.ca.example.net/") && !Permits("mcgill.ca", "https://mcgill.ca:8443/"), "domain boundaries and ports");
        Expect(Permits("*.mcgill.ca", "https://mycourses.mcgill.ca/") && !Permits("*.mcgill.ca", "https://mcgill.ca/"), "explicit wildcard excludes apex");
        Expect(Permits("https://example.org/course?id=4", "https://example.org/course?id=4") && !Permits("https://example.org/course?id=4", "https://example.org/course?id=5")
            && !Permits("https://example.org/course", "https://example.org/course#another-route") && !Permits("https://example.org/course", "http://example.org/course"), "precise page, query, fragment and scheme");
        Expect(Permits("例子.测试", "https://xn--fsqu00a.xn--0zwm56d/"), "internationalized host");
        Expect(!Permits("example.org", "https://someone@example.org/") && !Permits("example.org", "file:///C:/x") && !Permits("example.org", "data:text/html,abc"), "non-web schemes and credentials");
        Expect(ExitReason.Problem("......    ") != null && ExitReason.Problem("啊啊啊啊啊啊啊啊啊啊啊啊啊啊啊") != null &&
            ExitReason.Problem("我要去接正在车站等我的家人，回来继续完成这项作业。") == null, "exit reason validation");
        Expect(AppRules.IsBrowser(@"C:\Apps\msedge.exe") && !AppRules.IsBrowser(@"C:\Apps\Paint.exe"), "ordinary browser cannot be granted app-wide access");
        uint fixturePid = (uint)Environment.ProcessId;
        string systemApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SystemApps");
        Expect(DesktopWindows.IsSystemCapture(Path.Combine(Environment.SystemDirectory, "SnippingTool.exe"), fixturePid) &&
            DesktopWindows.IsSystemCapture(Path.Combine(systemApps, @"MicrosoftWindows.Client.CBS_cw5n1h2txyewy\ScreenClipping\ScreenClippingHost.exe"), fixturePid),
            "legacy Windows snipping components are preserved from their OS locations");
        Expect(!DesktopWindows.IsSystemCapture(Path.Combine(Root, "SnippingTool.exe"), fixturePid) &&
            !DesktopWindows.IsSystemCapture(Path.Combine(Root, "ScreenClippingHost.exe"), fixturePid) &&
            !DesktopWindows.IsSystemCapture(Path.Combine(Root, "ScreenSketch.exe"), fixturePid),
            "unpackaged namesakes do not receive the capture exemption");
        var lgBin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "LG Electronics", "LG Switch", "bin");
        var verified = LgDisplayRuntime.ServiceFamily(new Dictionary<uint, string> { [7] = "LGSwitchControlService.exe", [50] = "LGCalibratorScheduler.exe" },
            [new(9, 8, "OpacityWnd.exe"), new(8, 7, "LGSwitchApplicationManager.exe"), new(7, 4, "LGSwitchControlService.exe"),
             new(10, 7, "browser.exe"), new(11, 10, "LG Switch.exe"), new(20, 4, "LG Switch.exe"), new(50, 4, "LG Switch.exe")]);
        Expect(verified.SetEquals([7u, 8u, 9u]), "only verified LG service roots and named display helpers inherit the exception");
        HashSet<uint>? cached = verified;
        Expect(LgDisplayRuntime.Preserve(Path.Combine(lgBin, "LG Switch.exe"), 20, ref cached) &&
            LgDisplayRuntime.Preserve(Path.Combine(lgBin, "SmartMonitorControlService.exe"), 20, ref cached) &&
            LgDisplayRuntime.Preserve("", 9, ref cached) && !LgDisplayRuntime.Preserve("", 20, ref cached) &&
            !LgDisplayRuntime.Preserve(@"C:\Apps\LG Switch.exe", 7, ref cached) &&
            !LgDisplayRuntime.Preserve(Path.Combine(lgBin, "LGFirmwareUpdater.exe"), 7, ref cached),
            "genuine LG paths and protected service family preserved while unrelated apps stay subject to the whitelist");
    }

    // Optional read-only check for a PC with LG Smart Monitor installed. No window operations.
    private static int InstalledLg()
    {
        bool monitorFound = false, allPreserved = true;
        HashSet<uint>? cached = null;
        foreach (var name in new[] { "SmartMonitorControlService", "LGSwitchControlService", "LGCalibratorScheduler", "LGCalibrationSchedulerHelper" })
        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process)
            {
                uint id = (uint)process.Id;
                string image = Win.Image(id);
                bool preserved = LgDisplayRuntime.Preserve(image, id, ref cached);
                Console.WriteLine($"{name} ({id}): preserve={preserved}; identity={(image.Length == 0 ? "service family" : "installed path")}");
                allPreserved &= preserved;
                monitorFound |= name == "SmartMonitorControlService";
            }
        }
        return monitorFound && allPreserved ? 0 : 1;
    }

    private static void Pump(int ms = 35)
    {
        var until = Environment.TickCount64 + ms;
        do
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame); Thread.Sleep(9);
        } while (Environment.TickCount64 < until);
    }
    private static void Until(Func<bool> predicate, string text, int timeout = 6500)
    {
        var end = Environment.TickCount64 + timeout;
        while (!predicate()) { if (Environment.TickCount64 >= end) throw new TimeoutException(text); Pump(); }
        Ok(text);
    }
    private static void Await(Task task, int timeout = 22000)
    { Until(() => task.IsCompleted, "asynchronous operation returned", timeout); task.GetAwaiter().GetResult(); }
    private static T Await<T>(Task<T> task) { Await((Task)task); return task.GetAwaiter().GetResult(); }
    private static Process Spawn(string exe, params string[] args)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info)!;
    }

    private static int Fixture(string key, int parentId)
    {
        using var parent = Process.GetProcessById(parentId);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var handles = new List<long>();
        void Make(WindowState state, bool visible)
        {
            var window = new Window { Title = key + "-" + handles.Count, Width = 220, Height = 130, WindowState = state,
                Content = new TextBox { Text = "Unsaved fixture text" } };
            window.Show(); handles.Add(new WindowInteropHelper(window).Handle); if (!visible) window.Hide();
        }
        Make(WindowState.Normal, true); Make(WindowState.Minimized, true); Make(WindowState.Maximized, true); Make(WindowState.Normal, false);
        var file = Path.Combine(Root, key + ".json");
        Store.Write(file, handles);
        using var more = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\" + key + "-more");
        using var stop = new EventWaitHandle(false, EventResetMode.ManualReset, "Local\\" + key + "-stop");
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        timer.Tick += (_, _) =>
        {
            if (parent.HasExited || stop.WaitOne(0)) { app.Shutdown(); return; }
            if (more.WaitOne(0)) { Make(WindowState.Normal, true); Store.Write(file, handles); }
        };
        timer.Start(); return app.Run();
    }

    private static void Snapshot(FrameworkElement element, string name)
    {
        element.UpdateLayout();
        var image = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        image.Render(element);
        var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(Path.Combine(Root, name + ".png")); png.Save(file);
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed) yield return typed;
            foreach (var item in Descendants<T>(child)) yield return item;
        }
    }
    private static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void DesktopAndUi()
    {
        var store = Data();
        string token = Guid.NewGuid().ToString("N"), deniedKey = "denied-" + token, goodKey = "allowed-" + token;
        string allowedExe = Path.Combine(AppContext.BaseDirectory, "FocusLock.AllowedFixture.exe");
        File.Copy(Environment.ProcessPath!, allowedExe, true);
        using var deny = Spawn(Environment.ProcessPath!, "--fixture", deniedKey, Environment.ProcessId.ToString());
        using var allow = Spawn(allowedExe, "--fixture", goodKey, Environment.ProcessId.ToString());
        string deniedFile = Path.Combine(Root, deniedKey + ".json"), goodFile = Path.Combine(Root, goodKey + ".json");
        List<nint> Handles(string file) => Store.Read<List<long>>(file).Select(h => (nint)h).ToList();
        Until(() => File.Exists(deniedFile) && File.Exists(goodFile), "real fixture windows created");
        var bad = Handles(deniedFile); var good = Handles(goodFile);
        using var more = EventWaitHandle.OpenExisting("Local\\" + deniedKey + "-more");
        using var moreGood = EventWaitHandle.OpenExisting("Local\\" + goodKey + "-more");
        using var stopDeny = EventWaitHandle.OpenExisting("Local\\" + deniedKey + "-stop");
        using var stopAllow = EventWaitHandle.OpenExisting("Local\\" + goodKey + "-stop");
        try
        {
            using var study = new TestSite();
            var studyPage = SiteRule.Parse(study.Root + "/study");
            var prefs = new Preferences(25, [new AllowedApp(allowedExe, "允许的测试应用")], [SiteRule.Parse("mcgill.ca"), SiteRule.Parse("https://example.org/course?id=4"), studyPage]);
            store.SavePreferences(Preferences.Default);
            StandaloneBreaks(store, good, bad, more, () => Handles(deniedFile));
            var main = new MainWindow(store); main.Show(); Pump(220);
            using var chrome = new TestChromeLink(store);
            Until(() => chrome.Mode == "idle", "desktop communicates with the Chrome native connection");
            foreach (var site in prefs.Sites)
            {
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                {
                    var dialog = Application.Current.Windows.Cast<Window>().Single(w => w.Title.StartsWith("添加网页"));
                    Descendants<TextBox>(dialog).Single().Text = site.Page == null ? site.Host : site.StartUrl;
                    Click(Descendants<Button>(dialog).Single(b => Equals(b.Content, "添加")));
                });
                Click((Button)main.FindName("AddSite"));
            }
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                var dialog = Application.Current.Windows.Cast<Window>().Single(w => w.Title.StartsWith("添加应用"));
                var list = Descendants<ListBox>(dialog).Single();
                list.SelectedItem = list.Items.Cast<ListBoxItem>().Single(i => ((AllowedApp)i.Tag).Path.Equals(allowedExe, StringComparison.OrdinalIgnoreCase));
                Click(Descendants<Button>(dialog).Single(b => Equals(b.Content, "添加选中应用")));
            });
            Click((Button)main.FindName("AddApp"));
            var saved = store.LoadPreferences();
            Expect(saved.Sites.SequenceEqual(prefs.Sites) && saved.Apps.Single().Path == allowedExe, "both allowlists saved through ordinary add dialogs");
            Snapshot((FrameworkElement)main.Content, "setup");
            main.Width = 690; main.Height = 485; Pump(120); Snapshot((FrameworkElement)main.Content, "compact");
            main.Width = 912; main.Height = 624;
            Click((Button)main.FindName("MainAction"));
            Until(() => store.History().Any(s => s.Outcome == Outcome.Running) && !Win.IsWindowVisible(bad[0]), "starting through the UI hides existing unlisted windows", 14000);
            Expect(!Win.IsWindowVisible(bad[1]) && !Win.IsWindowVisible(bad[2]) && !Win.IsWindowVisible(bad[3]) && good.Take(3).All(Win.IsWindowVisible), "allowed windows remain switchable; minimized/maximized denied windows hidden");
            Pump(280); Snapshot((FrameworkElement)main.Content, "active");
            int deniedCount = Handles(deniedFile).Count;
            more.Set(); Until(() => Handles(deniedFile).Count > deniedCount && !Win.IsWindowVisible(Handles(deniedFile)[^1]), "new disallowed window hidden");
            Win.Visible(bad[0], true); Pump(250);
            Until(() => !Win.IsWindowVisible(bad[0]), "re-shown disallowed window hidden again");
            var current = store.History().Single(s => s.Outcome == Outcome.Running);
            DuringFocus(main, store, current, studyPage, chrome, good, bad, moreGood, () => Handles(goodFile));
            var closeProbe = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
            closeProbe.Tick += (_, _) =>
            {
                var dialog = Application.Current.Windows.Cast<Window>().FirstOrDefault(w => w.Title.StartsWith("提前结束"));
                if (dialog == null) return;
                closeProbe.Stop();
                var field = Descendants<TextBox>(dialog).Single();
                var submit = Descendants<Button>(dialog).Single(b => Equals(b.Content, "记录并结束"));
                field.Text = "不想写"; Expect(!submit.IsEnabled && store.Get(current.Id).Outcome == Outcome.Running, "short reason rejected on title-bar close");
                Snapshot((FrameworkElement)dialog.Content, "reason");
                Click(Descendants<Button>(dialog).Single(b => Equals(b.Content, "继续专注")));
            };
            closeProbe.Start(); main.Close(); Pump(350);
            Expect(main.IsVisible && !Win.IsWindowVisible(bad[0]), "canceling a close keeps the lock active");
            string reason = "我要去接正在车站等我的家人，回来继续完成这项作业。";
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                var dialog = Application.Current.Windows.Cast<Window>().Single(w => w.Title.StartsWith("提前结束"));
                Descendants<TextBox>(dialog).Single().Text = reason;
                Click(Descendants<Button>(dialog).Single(b => Equals(b.Content, "记录并结束")));
            });
            Click((Button)main.FindName("MainAction"));
            Until(() => store.Get(current.Id).Outcome == Outcome.EarlyExit && Win.IsWindowVisible(bad[0]) &&
                Equals(((Button)main.FindName("MainAction")).Content, "开始专注"), "validated reason releases the UI and restores windows");
            Expect(store.Get(current.Id).Reason == reason && !deny.HasExited && Win.IsIconic(bad[1]) && IsZoomed(bad[2]) && !Win.IsWindowVisible(bad[3]),
                "reason persisted, process still alive, original window placement and prior hidden state preserved");
            Expect(!Application.Current.Windows.OfType<CompletionNotice>().Any(), "early exit does not announce a completed timer");
            Click((Button)main.FindName("HistoryTab")); Pump(); Snapshot((FrameworkElement)main.Content, "history");
            main.Close();
            var expiring = FocusSession.Begin(prefs with { Minutes = 1 }) with { StartTick = Environment.TickCount64 - 57000, Started = DateTimeOffset.UtcNow.AddSeconds(-57) };
            store.Create(expiring);
            using (var g = Guard.Launch(expiring.Id))
            {
                Until(() => !Win.IsWindowVisible(bad[0]), "timer test acquired the windows");
                Until(() => g.HasExited && Win.IsWindowVisible(bad[0]) && store.Get(expiring.Id).Outcome == Outcome.Completed, "deadline releases windows automatically");
            }
            var interrupted = FocusSession.Begin(prefs); store.Create(interrupted);
            using var signal = new EventWaitHandle(false, EventResetMode.ManualReset, Guard.Name(interrupted.Id, "test-owner-exit"));
            using var parent = Spawn(Environment.ProcessPath!, "--owner", interrupted.Id.ToString("N"));
            Until(() => !Win.IsWindowVisible(bad[0]), "independent guardian active");
            signal.Set();
            Until(() => parent.HasExited && Win.IsWindowVisible(bad[0]) && store.Get(interrupted.Id).Outcome == Outcome.Interrupted, "abrupt owner loss restores windows and records an interruption");
            var restarted = new MainWindow(store); restarted.Show(); Pump();
            Expect(!Application.Current.Windows.OfType<CompletionNotice>().Any(), "reopening history after an interruption does not replay a completion notice");
            Expect(Equals(((Button)restarted.FindName("MainAction")).Content, "补记中断原因"), "next session requires an explanation for interruption");
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                var dialog = Application.Current.Windows.Cast<Window>().Single(w => w.Title.StartsWith("补记"));
                Descendants<TextBox>(dialog).Single().Text = reason;
                Click(Descendants<Button>(dialog).Single(b => Equals(b.Content, "保存理由")));
            });
            Click((Button)restarted.FindName("MainAction"));
            Expect(store.Get(interrupted.Id).Reason == reason && Equals(((Button)restarted.FindName("MainAction")).Content, "开始专注"), "interruption explanation saved before the next session");
            restarted.Close();
            var notice = new CompletionNotice(expiring); notice.Show(); Pump(150);
            Snapshot((FrameworkElement)notice.Content, "completion-notice");
            Click(Descendants<Button>(notice).Single(b => Equals(b.Content, "关闭")));
            Expect(!notice.IsVisible, "completion notice can be dismissed immediately");
            var lost = FocusSession.Begin(prefs); store.Create(lost);
            using var lostGuard = Guard.Launch(lost.Id);
            Until(() => !Win.IsWindowVisible(bad[0]), "recovery fixture was hidden");
            lostGuard.Kill(); lostGuard.WaitForExit(4000);
            Guard.Recover(store);
            Expect(Win.IsWindowVisible(bad[0]) && !Win.IsWindowVisible(bad[3]) && store.Get(lost.Id).Outcome == Outcome.Interrupted,
                "write-ahead journal restores only originally visible windows after a guardian crash");
        }
        finally { stopDeny.Set(); stopAllow.Set(); deny.WaitForExit(3500); allow.WaitForExit(3500); }
    }

    [System.Runtime.InteropServices.DllImport("user32")] private static extern bool IsZoomed(nint hwnd);

    private static void Published(string executable, bool checkEarlyExit)
    {
        if (Mutex.TryOpenExisting(Program.InstanceName, out var other)) { other.Dispose(); throw new Exception("A real FocusLock instance is already open."); }
        ChromeFixture.CheckWaitingHost(executable, Path.Combine(Root, "closed-app"));
        using var site = new TestSite();
        using var leisure = new TestSite();
        var local = Path.Combine(Root, "published-user");
        var store = new Store(Path.Combine(local, "FocusLock"));
        var rule = SiteRule.Parse(site.Root + "/study");
        site.RedirectTo = leisure.Root + "/redirect-destination";
        store.SavePreferences(new Preferences(1, [], [rule, SiteRule.Parse(site.Root + "/redirect")]) { BreakMinutes = 1 });
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        info.Environment["LOCALAPPDATA"] = local;
        info.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = Path.Combine(Root, "runtime");
        using var process = Process.Start(info)!;
        nint Find(Func<string, bool> title)
        {
            nint found = 0;
            Win.EnumWindows((h, _) =>
            {
                if (Win.Pid(h) != (uint)process.Id || !Win.IsWindowVisible(h) || !title(Win.Title(h))) return true;
                found = h; return false;
            }, 0);
            return found;
        }
        void Invoke(nint window, string name)
        {
            var element = AutomationElement.FromHandle(window).FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button), new PropertyCondition(AutomationElement.NameProperty, name)));
            if (element == null) throw new Exception("Missing button: " + name);
            ((InvokePattern)element.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        }
        try
        {
            nint main = 0;
            Until(() => (main = Find(t => t == "FocusLock")) != 0, "published EXE starts on the private desktop", 22000);
            using var chrome = new ChromeFixture(Root, executable, local);
            Until(chrome.Listening, "matching Chrome for Testing starts in a temporary profile", 15000);
            string? worker = null, study = null;
            try
            {
                Until(() => (worker = chrome.Target(ChromeNative.Origin + "worker.js")) != null, "Chrome extension service worker loads", 16000);
                Until(() => AutomationElement.FromHandle(main).FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, "Chrome 已连接 · 使用现有标签页和登录状态。")) != null,
                    "published app receives the native hello from the real extension", 45000);
                worker = chrome.Target(ChromeNative.Origin + "worker.js") ?? worker;
                study = chrome.NewTab(rule.StartUrl);
                Until(() => site.Visits > 0, "study page is loaded in the temporary profile before focus", 12000);
            }
            catch
            {
                File.AppendAllText(Log, "Test targets: " + chrome.TestTargets() + Environment.NewLine);
                File.AppendAllText(Log, $"Local fixture accepted {site.Accepted} connections and {site.HttpRequests} GET requests." + Environment.NewLine);
                if (study != null) File.AppendAllText(Log, "Fixture document: " + chrome.Eval(study, "[document.readyState,document.title,document.body?.innerText.slice(0,450),location.href]") + Environment.NewLine);
                if (chrome.Target(ChromeNative.Origin + "worker.js") is {} liveWorker)
                    File.AppendAllText(Log, "Fixture connection: " + chrome.Eval(liveWorker, "(async()=>[!!port,state.mode,state.revision,await chrome.tabs.query({}).then(t=>t.map(x=>[x.status,x.url,x.pendingUrl,x.discarded]))])()") + Environment.NewLine);
                throw;
            }
            Until(() => chrome.Eval(study!, "document.readyState").GetString() == "complete", "fixture page loaded before focus");
            chrome.Eval(study!, "document.cookie='fixture_login=present;path=/'; let note=document.createElement('input'); note.id='draft'; note.value='unsaved text'; document.body.append(note); true");
            var away = leisure.Root + "/existing";
            var awayTab = chrome.NewTab(away);
            Until(() => leisure.Visits > 0 && chrome.Eval(awayTab, "document.readyState").GetString() == "complete", "off-list tab exists before the session");
            string jsAway = JsonSerializer.Serialize(away);
            JsonElement Worker(string expr) => chrome.Eval(worker!, expr);
            Invoke(main, "开始专注");
            Until(() => store.History().Any(s => s.Outcome == Outcome.Running), "published EXE starts a real one-minute session", 15000);
            var focusId = store.History().Single().Id;
            nint browser = 0;
            Until(() => (browser = chrome.BrowserWindow()) != 0 && ChromeNative.Approved(browser, focusId) && Win.IsWindowVisible(browser),
                "only the Chrome window verified by its native extension page is restored", 18000);
            string activeUrl = "chrome.tabs.query({active:true,lastFocusedWindow:true}).then(t=>t[0]?.url)";
            Until(() => Worker(activeUrl).GetString() == ChromeNative.Origin + "focus.html", "already loaded off-list tab switches to the in-Chrome whitelist");
            Invoke(main, "打开 " + rule.Label);
            Until(() => Worker(activeUrl).GetString() == rule.StartUrl, "open button selects the existing signed-in Chrome tab");
            Expect(chrome.Eval(study!, "document.cookie.includes('fixture_login=present') && document.querySelector('#draft').value==='unsaved text'").GetBoolean(),
                "login cookie and unsaved form survive focus activation without copying a profile");
            chrome.OpenPrivateWindow(); nint incognito = 0;
            Until(() => (incognito = chrome.PrivateWindow()) != 0 && !Win.IsWindowVisible(incognito) && !ChromeNative.Approved(incognito, focusId),
                "an incognito window of the same Chrome process remains inaccessible", 12000);
            Worker("chrome.tabs.query({}).then(t=>chrome.tabs.update(t.find(x=>x.url===" + jsAway + ").id,{active:true})).then(()=>true)");
            Until(() => Worker(activeUrl).GetString() == ChromeNative.Origin + "focus.html", "reactivating the retained off-list tab returns to the whitelist");
            int originalVisits = leisure.Visits;
            Worker("chrome.tabs.create({url:" + JsonSerializer.Serialize(leisure.Root + "/denied") + "}).then(()=>true)");
            Worker("chrome.tabs.create({url:" + JsonSerializer.Serialize(site.Root + "/redirect") + "}).then(()=>true)");
            string frameUrl = JsonSerializer.Serialize(leisure.Root + "/embed");
            chrome.Eval(study!, "let iframe=document.createElement('iframe');iframe.src=" + frameUrl + ";document.body.append(iframe);true");
            Pump(750); Expect(leisure.Visits == originalVisits, "Chrome blocks off-list navigation, redirected documents and embedded frames before the destination is fetched");
            Invoke(main, "打开 " + rule.Label);
            Until(() => Worker(activeUrl).GetString() == rule.StartUrl, "permitted study tab remains available");
            chrome.Eval(study!, "history.pushState({},'', '/off-list-route');true");
            Until(() => Worker(activeUrl).GetString() == ChromeNative.Origin + "focus.html", "same-document off-list navigation cannot remain selected");
            chrome.Eval(study!, "history.back();true");
            Until(() => chrome.Eval(study!, "location.href").GetString() == rule.StartUrl, "the same study document and draft survive a history change");
            Invoke(main, "打开 " + rule.Label);
            if (checkEarlyExit)
            {
                var ask = Task.Run(() => Invoke(main, "提前结束…"));
                nint dialog = 0;
                Until(() => (dialog = Find(t => t.StartsWith("提前结束专注"))) != 0, "early exit opens the reason prompt");
                var field = AutomationElement.FromHandle(dialog).FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
                const string reason = "我要先离开电脑处理紧急事务，稍后回来继续学习。";
                ((ValuePattern)field.GetCurrentPattern(ValuePattern.Pattern)).SetValue(reason);
                Invoke(dialog, "记录并结束"); Await(ask);
                Until(() => store.Get(focusId).Reason == reason && Win.IsWindowVisible(incognito) &&
                    Worker("chrome.declarativeNetRequest.getSessionRules().then(r=>r.length)").GetInt32() == 0,
                    "recorded exit releases the same Chrome profile and restores other windows");
                chrome.NewTab(leisure.Root + "/after-exit");
                Until(() => leisure.Visits > originalVisits && chrome.Target(away) == awayTab, "retained and new off-list pages are usable after recorded exit");
                ((WindowPattern)AutomationElement.FromHandle(main).GetCurrentPattern(WindowPattern.Pattern)).Close();
                Until(() => process.HasExited, "published app shuts down cleanly");
                return;
            }
            nint picker = 0;
            var openMovement = Task.Run(() => Invoke(main, "活动休息…"));
            Until(() => (picker = Find(t => t == "活动休息 · FocusLock")) != 0, "published focus exposes movement-only picker");
            Expect(AutomationElement.FromHandle(picker).FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, "自由休息")) == null,
                "published mid-focus dialog exposes no free-rest control");
            Invoke(picker, "开始休息"); Await(openMovement);
            Until(() => store.Get(focusId).Pauses.Count == 1 && !Win.IsWindowVisible(browser), "published activity break removes the working browser from switching");
            Until(() => Worker("chrome.tabs.query({}).then(t=>t.find(x=>x.url===" + JsonSerializer.Serialize(rule.StartUrl) + ").mutedInfo.muted)").GetBoolean(), "activity break mutes the original study tab");
            var frozen = store.Get(focusId).Remaining; Pump(950);
            Expect(store.Get(focusId).Remaining == frozen, "published focus countdown is actually paused");
            ((WindowPattern)AutomationElement.FromHandle(main).GetCurrentPattern(WindowPattern.Pattern)).SetWindowVisualState(WindowVisualState.Minimized);
            Until(() => Win.IsIconic(main), "main workbench is minimized during the activity break");
            Until(() => Win.IsWindowVisible(browser) && Find(t => t == "休息结束 · FocusLock") != 0, "one-minute movement break expires and automatically restores only the focus workspace", 68000);
            Expect(store.Get(focusId).Outcome == Outcome.Running && store.Get(focusId).Remaining > TimeSpan.Zero, "focus resumes with time remaining after the movement reminder");
            Until(() => store.Get(focusId).Outcome == Outcome.Completed, "published one-minute focus completes after its actual working time", 72000);
            nint notice = 0;
            Until(() => (notice = Find(t => t == "专注完成 · FocusLock")) != 0, "published completion notice appears even with the main window minimized");
            var details = AutomationElement.FromHandle(notice).FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "SessionTime"));
            Expect(details != null && details.Current.Name.Contains("1 分钟") && Win.IsIconic(main) && Win.GetForegroundWindow() != notice,
                "notice reports this session without restoring the workbench or taking focus");
            var openPost = Task.Run(() => Invoke(notice, "选择休息"));
            Until(() => (picker = Find(t => t == "选择休息模式 · FocusLock")) != 0, "focus-completion notice opens the post-focus choice");
            var freeOption = AutomationElement.FromHandle(picker).FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.NameProperty, "自由休息"));
            ((SelectionItemPattern)freeOption.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            Invoke(picker, "开始休息"); Await(openPost);
            Until(() => store.History().Any(s => s.Kind == SessionKind.FreeBreak && s.Outcome == Outcome.Running), "published free break starts after completed focus");
            chrome.NewTab(leisure.Root + "/off-list");
            Until(() => leisure.Visits > originalVisits, "free break can freely open off-list websites in the same Chrome profile");
            Expect(Win.IsWindowVisible(incognito), "free time restores the original incognito window as well");
            Expect(chrome.Target(away) == awayTab && chrome.Eval(study!, "document.querySelector('#draft').value").GetString() == "unsaved text",
                "all original Chrome tabs and their live form state survive the full cycle");
            var rest = store.History().Single(s => s.Kind == SessionKind.FreeBreak);
            Until(() => store.Get(rest.Id).Outcome == Outcome.Completed && (notice = Find(t => t == "休息结束 · FocusLock")) != 0,
                "published free break reaches its real one-minute deadline and shows its own reminder", 69000);
            Expect(store.Get(rest.Id).AfterFocusId == focusId && store.History().All(s => s.Outcome == Outcome.Completed), "break completion returns to idle with distinct history");
            Until(() => !Win.IsWindow(notice), "completion notice dismisses automatically", 20000);
            Pump(700); Expect(Find(t => t == "休息结束 · FocusLock") == 0, "rest completion notice does not repeat");
            ((WindowPattern)AutomationElement.FromHandle(main).GetCurrentPattern(WindowPattern.Pattern)).Close();
            Until(() => process.HasExited, "published app closes after normal expiry");
        }
        finally { if (!process.HasExited) { process.Kill(); process.WaitForExit(5000); } }
    }

}
