using System.Diagnostics;
using System.IO;
using System.Windows.Threading;

namespace FocusLock;

internal static class Guard
{
    public static string Name(Guid id, string part) => @"Local\FocusLock." + part + "." + id.ToString("N");
    public static string WarningFile(Store store, Guid id) => Path.Combine(store.Recovery, id.ToString("N") + ".warning");
    public static bool Enter(Mutex gate, int milliseconds)
    {
        try { return gate.WaitOne(milliseconds); } catch (AbandonedMutexException) { return true; }
    }

    public static Process Launch(Guid id)
    {
        using var parent = Process.GetCurrentProcess();
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add("--guard");
        info.ArgumentList.Add(id.ToString("N"));
        info.ArgumentList.Add(parent.Id.ToString());
        info.ArgumentList.Add(parent.StartTime.ToUniversalTime().Ticks.ToString());
        return Process.Start(info) ?? throw new IOException("无法启动窗口管理进程。");
    }

    public static void Recover(Store store)
    {
        var running = store.History().Where(s => s.Outcome == Outcome.Running).Select(s => s.Id).ToHashSet();
        var ids = store.Ids(store.Recovery).Concat(running).Distinct().ToArray();
        foreach (var id in ids)
        {
            using var gate = new Mutex(false, Name(id, "guard"));
            if (!Enter(gate, 1500)) continue;
            try
            {
                new WindowJournal(store, id).Restore();
                if (running.Contains(id))
                    store.Update(id, s => s.Outcome == Outcome.Running ? s.Finish(Outcome.Interrupted, note: "上次会话意外中断。") : s);
                File.Delete(WarningFile(store, id));
            }
            finally { gate.ReleaseMutex(); }
        }
    }

    public static int Run(Store store, Guid id, int parentId, long parentTicks)
    {
        using var gate = new Mutex(false, Name(id, "guard"));
        if (!Enter(gate, 0)) return 2;
        var journal = new WindowJournal(store, id);
        Outcome ending = Outcome.Interrupted;
        string? note = "FocusLock 意外退出，窗口已请求恢复。";
        try
        {
            using var parent = Process.GetProcessById(parentId);
            if (parent.StartTime.ToUniversalTime().Ticks != parentTicks || parent.HasExited) return 3;
            var session = store.Get(id);
            if (session.Outcome != Outcome.Running) return 0;
            using var changed = new EventWaitHandle(false, EventResetMode.AutoReset, Name(id, "changed"));
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, Name(id, "ready"));
            using var chromeChanged = new EventWaitHandle(false, EventResetMode.AutoReset, Name(id, "chrome"));
            var windows = new DesktopWindows(Environment.ProcessId, parent.Id);
            var allowed = session.Apps.Where(a => !AppRules.IsBrowser(a.Path)).Select(a => a.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var dispatcher = Dispatcher.CurrentDispatcher;
            var queued = new HashSet<nint>();
            long lastSweep = 0;
            bool stopping = false, posted = false;
            SessionKind? appliedMode = null;
            long retryFocusWindows = 0;
            string? lastWarning = null;

            void Stop(Outcome result, string? message)
            {
                if (stopping) return;
                stopping = true;
                ending = result;
                note = message;
                dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
            }

            void Enforce(bool initial = false)
            {
                if (stopping) return;
                try
                {
                    if (parent.HasExited) { Stop(Outcome.Interrupted, "主程序已被系统结束。"); return; }
                    bool updated = changed.WaitOne(0);
                    if (updated) session = store.Get(id);
                    if (session.Outcome == Outcome.Running && session.Remaining == TimeSpan.Zero)
                    {
                        // A movement break may have been committed just before our cached deadline.
                        // Settle expiry under the same record mutex used when the UI starts a break.
                        session = store.Update(id, s => s.Outcome == Outcome.Running && s.Remaining == TimeSpan.Zero ? s.Finish(Outcome.Completed) : s);
                    }
                    if (session.Outcome != Outcome.Running) { Stop(session.Outcome, session.Note); return; }
                    long now = Environment.TickCount64;
                    var mode = session.ModeAt(now);
                    if (mode == SessionKind.FreeBreak)
                    {
                        if (initial) ready.Set();
                        return;
                    }
                    bool switched = mode != appliedMode;
                    bool chromeUpdated = chromeChanged.WaitOne(0);
                    bool AllowedChrome(nint h) => session.Sites.Count != 0 && ChromeNative.Approved(h, id);
                    if (mode == SessionKind.Focus && (chromeUpdated || appliedMode == SessionKind.ActivityBreak || (retryFocusWindows != 0 && now >= retryFocusWindows)))
                        retryFocusWindows = journal.Restore(focusAppsOnly: true, AllowedChrome) ? 0 : now + 2000;
                    if (mode == SessionKind.ActivityBreak) retryFocusWindows = 0;
                    appliedMode = mode;
                    bool sweep = initial || updated || switched || chromeUpdated || now - lastSweep >= 600;
                    if (!sweep && queued.Count == 0) return;
                    var candidates = windows.Visible(sweep ? null : queued);
                    queued.Clear();
                    if (sweep) lastSweep = Environment.TickCount64;
                    journal.Hide(mode == SessionKind.ActivityBreak ? candidates : candidates.Where(s => !allowed.Contains(s.Path) && !AllowedChrome(s.Handle)).ToList(), allowed);
                    if (sweep && journal.Warning != lastWarning)
                    {
                        if (journal.Warning == null) File.Delete(WarningFile(store, id));
                        else Store.Write(WarningFile(store, id), journal.Warning);
                        lastWarning = journal.Warning;
                    }
                    if (initial || switched || updated) ready.Set();
                }
                catch (Exception e) { Stop(Outcome.Interrupted, "窗口管理中断：" + e.Message); }
            }

            Win.EventProc events = (_, evt, hwnd, obj, child, _, _) =>
            {
                if (stopping || hwnd == 0 || (evt == 0x8002 && (obj != 0 || child != 0))) return;
                queued.Add(hwnd);
                if (posted) return;
                posted = true;
                dispatcher.BeginInvoke(() => { posted = false; Enforce(); }, DispatcherPriority.Input);
            };
            bool locksWindows = session.Kind != SessionKind.FreeBreak;
            var foregroundHook = locksWindows ? Win.SetWinEventHook(3, 3, 0, events, 0, 0, 2) : 0;
            var showHook = locksWindows ? Win.SetWinEventHook(0x8002, 0x8002, 0, events, 0, 0, 2) : 0;
            var timer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher) { Interval = TimeSpan.FromMilliseconds(140) };
            timer.Tick += (_, _) => Enforce();
            try
            {
                timer.Start();
                dispatcher.BeginInvoke(() => Enforce(true));
                Dispatcher.Run();
            }
            finally
            {
                timer.Stop();
                if (foregroundHook != 0) Win.UnhookWinEvent(foregroundHook);
                if (showHook != 0) Win.UnhookWinEvent(showHook);
                GC.KeepAlive(events);
            }
            return 0;
        }
        catch (Exception e) { note = "窗口管理进程中断：" + e.Message; return 1; }
        finally
        {
            // Release first on expiry or a crash, even if logging is temporarily unavailable.
            try { journal.Restore(); }
            finally
            {
                try { store.Update(id, s => s.Outcome != Outcome.Running ? s : s.Finish(ending, note: note)); }
                finally { gate.ReleaseMutex(); }
            }
        }
    }
}
