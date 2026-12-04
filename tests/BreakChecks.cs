using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace FocusLock.Checks;

internal static partial class Checks
{
    private static void BreakRules()
    {
        var start = FocusSession.Begin(Preferences.Default with { Minutes = 2 }) with { StartTick = 100000 };
        var legacy = JsonSerializer.SerializeToNode(start, Store.Json)!.AsObject();
        legacy.Remove("Kind"); legacy.Remove("AfterFocusId"); legacy.Remove("Pauses");
        var restored = legacy.Deserialize<FocusSession>(Store.Json)!;
        Expect(restored.Kind == SessionKind.Focus && restored.Pauses.Count == 0 && restored.RemainingAt(110000).TotalSeconds == 110 &&
            JsonSerializer.Deserialize<Preferences>("{\"Minutes\":25,\"Apps\":[],\"Sites\":[]}", Store.Json)!.BreakMinutes == 5,
            "existing settings and focus records retain their previous timer and whitelist behavior");
        var paused = start.StartMovementPause(1, 110000);
        Expect(paused.ModeAt(111000) == SessionKind.ActivityBreak && paused.RemainingAt(110000) == paused.RemainingAt(165000) &&
            paused.RemainingAt(171000).TotalSeconds == 109 && paused.Deadline == start.Deadline.AddMinutes(1),
            "only movement time is subtracted from elapsed focus; focus automatically resumes at the break deadline");
        var resumed = paused.ResumeAt(120000);
        var twice = resumed.StartMovementPause(1, 130000);
        Expect(resumed.Deadline == start.Deadline.AddSeconds(10) && twice.RemainingAt(191000).TotalSeconds == 99,
            "multiple breaks and an early return extend focus by their actual durations");
        var db = new Store(Path.Combine(Root, "admission"));
        var done = start.Finish(Outcome.Completed);
        db.Create(done);
        var inProgress = db.CreateFocus(Preferences.Default);
        bool rejected = false;
        try { db.CreatePostFocusBreak(done.Id, SessionKind.FreeBreak, 1); } catch (InvalidOperationException) { rejected = true; }
        Expect(rejected && db.History().Count == 2, "a completed older round cannot grant free time during current focus");
        db.Update(inProgress.Id, s => s.Finish(Outcome.EarlyExit, "提前离开需要前往车站接回家人再继续。"));
        rejected = false;
        try { db.CreatePostFocusBreak(inProgress.Id, SessionKind.FreeBreak, 1); } catch (InvalidOperationException) { rejected = true; }
        Expect(rejected, "early exit does not earn a post-focus free break");
    }

    private static void ChooseBreak(MainWindow main, bool during, SessionKind kind, int minutes)
    {
        var entry = (Button)main.FindName("BreakAction");
        Until(() => entry.IsEnabled && entry.IsVisible, "break entry is available in the expected state");
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            var dialog = Application.Current.Windows.Cast<Window>().Single(w => w.Owner == main && w.IsVisible);
            var radios = Descendants<RadioButton>(dialog).ToList();
            Expect(during ? radios.Count == 0 : radios.Count == 2, during ? "mid-focus picker has no free-break choice" : "completed focus offers both rest modes");
            if (!during) radios.Single(b => Equals(b.Content, kind == SessionKind.FreeBreak ? "自由休息" : "活动休息")).IsChecked = true;
            var field = Descendants<TextBox>(dialog).Single();
            var confirm = Descendants<Button>(dialog).Single(b => Equals(b.Content, "开始休息"));
            field.Text = "0"; Expect(!confirm.IsEnabled, "invalid break duration is rejected");
            field.Text = minutes.ToString();
            Snapshot((FrameworkElement)dialog.Content, during ? "movement-picker" : "post-focus-picker");
            Click(confirm);
        });
        Click(entry);
    }

    private static void StandaloneBreaks(Store db, List<nint> good, List<nint> bad, EventWaitHandle more, Func<List<nint>> deniedWindows)
    {
        var done = (FocusSession.Begin(Preferences.Default with { Minutes = 1 }) with
            { StartTick = Environment.TickCount64 - 60000, Started = DateTimeOffset.UtcNow.AddMinutes(-1) }).Finish(Outcome.Completed);
        db.Create(done);
        var main = new MainWindow(db); main.Show(); Pump(120);
        var action = (Button)main.FindName("MainAction");
        ChooseBreak(main, false, SessionKind.ActivityBreak, 1);
        Until(() => !Win.IsWindowVisible(good[0]) && !Win.IsWindowVisible(bad[0]), "standalone activity break hides all ordinary windows");
        var locked = db.History().Single(s => s.Outcome == Outcome.Running);
        Expect(locked.Kind == SessionKind.ActivityBreak && locked.AfterFocusId == done.Id, "activity break is linked to a naturally completed focus");
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            var dialog = Application.Current.Windows.Cast<Window>().Single(w => w.Title.StartsWith("提前结束活动休息"));
            var button = Descendants<Button>(dialog).Single(b => Equals(b.Content, "记录并结束"));
            Expect(!button.IsEnabled && !Win.IsWindowVisible(bad[0]), "early unlock of activity break still requires a reason");
            Descendants<TextBox>(dialog).Single().Text = "我要提前结束这次活动休息去处理刚到的紧急工作。";
            Click(button);
        });
        Click(action);
        Until(() => Equals(action.Content, "开始专注") && Win.IsWindowVisible(good[0]) && Win.IsWindowVisible(bad[0]), "early activity exit restores all original ordinary windows");
        Expect(db.Get(locked.Id).Reason?.Length > 15 && db.Get(done.Id).Outcome == Outcome.Completed, "locked-break reason stored separately from focus record");
        ChooseBreak(main, false, SessionKind.FreeBreak, 1);
        var free = db.History().Single(s => s.Outcome == Outcome.Running);
        int count = deniedWindows().Count;
        more.Set(); Until(() => deniedWindows().Count > count, "previously denied fixture opens another window during free time");
        Pump(1050);
        Expect(free.Kind == SessionKind.FreeBreak && !File.Exists(db.JournalPath(free.Id)) && Win.IsWindowVisible(deniedWindows()[^1]) &&
            Win.IsWindowVisible(bad[0]) && Win.IsWindowVisible(good[0]) && !Win.IsWindowVisible(bad[3]),
            "free rest leaves existing and newly opened applications under user control");
        Snapshot((FrameworkElement)main.Content, "free-break");
        Click(action);
        Until(() => Equals(action.Content, "开始专注") && db.Get(free.Id).Outcome == Outcome.EarlyExit, "free break can end immediately without an unlock dialog");
        main.Close();
    }

    private static void DuringFocus(MainWindow main, Store db, FocusSession focus, SiteRule site, TestChromeLink chrome, List<nint> good,
        List<nint> bad, EventWaitHandle moreGood, Func<List<nint>> allowedWindows)
    {
        var open = Descendants<Button>(main).Single(b => Equals(b.Tag, site));
        Click(open);
        Until(() => chrome.Opened == site.StartUrl, "open-site button routes the permitted page to Chrome");
        ChooseBreak(main, true, SessionKind.ActivityBreak, 1);
        Until(() => chrome.Mode == "lock" && !Win.IsWindowVisible(good[0]) && !Win.IsWindowVisible(bad[0]), "movement break locks Chrome and both classes of ordinary window");
        int count = allowedWindows().Count;
        moreGood.Set();
        Until(() => allowedWindows().Count > count && !Win.IsWindowVisible(allowedWindows()[^1]), "new whitelist windows are also withheld during movement");
        var paused = db.Get(focus.Id);
        var remaining = paused.Remaining; Pump(450);
        Expect(remaining == paused.Remaining && paused.Outcome == Outcome.Running, "work timer is frozen");
        Snapshot((FrameworkElement)main.Content, "movement-break");
        bool flashed = false;
        Win.EventProc shown = (_, _, hwnd, obj, child, _, _) => { if (obj == 0 && child == 0 && hwnd == bad[0]) flashed = true; };
        nint hook = Win.SetWinEventHook(0x8002, 0x8002, 0, shown, Win.Pid(bad[0]), 0, 0);
        try
        {
            Click((Button)main.FindName("BreakAction"));
            Until(() => chrome.Mode == "focus" && Win.IsWindowVisible(good[0]) && Win.IsWindowVisible(allowedWindows()[^1]), "early return restores only the current whitelist");
            Pump(300);
            Expect(hook != 0 && !flashed && !Win.IsWindowVisible(bad[0]) && !Win.IsWindowVisible(good[3]) && Win.IsIconic(good[1]) &&
                IsZoomed(good[2]) &&
                db.Get(focus.Id).Remaining < remaining, "unlisted window never flashes on return; placement, audio and remaining focus resume correctly");
        }
        finally { if (hook != 0) Win.UnhookWinEvent(hook); GC.KeepAlive(shown); }
    }
}
