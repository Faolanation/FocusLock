using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace FocusLock;

public sealed record RuleRow(string Label, string Detail, object Value, string Action)
{
    public string AccessibleAction => Action + " " + Label;
}

public partial class MainWindow : Window
{
    private readonly Store store;
    private readonly DesktopWindows desktop = new(Environment.ProcessId);
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private readonly EventWaitHandle activate = new(false, EventResetMode.AutoReset, Program.InstanceName + ".activate");
    private readonly ChromeLink chrome;
    private Preferences draft;
    private List<FocusSession> history = [];
    private FocusSession? active;
    private Process? guard;
    private EventWaitHandle? ready, changed;
    private Window? reasonWindow, breakWindow;
    private SessionKind? appliedMode;
    private CompletionNotice? completionNotice;
    private bool initialized, showHistory, preparing, ending, closeAfter, closed, retryRestore;
    private long lastStatus, nextRestore;
    private string? displayedWarning;

    internal MainWindow(Store store)
    {
        this.store = store;
        draft = store.LoadPreferences();
        InitializeComponent();
        chrome = new ChromeLink(Dispatcher, store);
        chrome.Changed += ChromeStatus;
        ChromeStatus();
        MinutesBox.Text = draft.Minutes.ToString();
        history = store.History();
        retryRestore = store.Ids(store.Recovery).Any();
        initialized = true;
        Refresh();
        if (store.UnreadableHistory > 0) Tell($"有 {store.UnreadableHistory} 条历史记录暂时无法读取。原文件仍在本机。", true);
        timer.Tick += Tick; timer.Start();
    }

    private FocusSession? MissingReason => history.FirstOrDefault(s => s.NeedsExplanation);
    private FocusSession? CompletedFocus => history.FirstOrDefault(s => s.Kind == SessionKind.Focus) is { Outcome: Outcome.Completed } done ? done : null;
    private bool ValidMinutes(out int minutes) => int.TryParse(MinutesBox.Text.Trim(), out minutes) && minutes is >= 1 and <= 1440;
    private static string TimeText(TimeSpan span)
    {
        var seconds = Math.Max(0L, (long)Math.Ceiling(span.TotalSeconds));
        return seconds >= 3600 ? $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}" : $"{seconds / 60:00}:{seconds % 60:00}";
    }

    private void Tell(string message, bool error = false)
    {
        Feedback.Foreground = Dialogs.Brush(this, error ? "ErrorInk" : "Quiet");
        Feedback.Text = message;
    }

    private void ChromeStatus()
    {
        WebHint.Text = chrome.RulesFailed ? "Chrome 未能应用本轮网页规则，浏览器窗口已收起。请检查过长的网址或规则数量。" :
            chrome.Connected ? "Chrome 已连接 · 使用现有标签页和登录状态。" :
            active?.Kind == SessionKind.Focus && active.Sites.Count > 0 ? "Chrome 已断开。扩展重新连接后会恢复已验证的窗口。" : "Chrome 未连接 · 首次使用网页白名单时连接。";
        SetupChrome.Visibility = active == null && !chrome.Connected ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetupChromeClick(object sender, RoutedEventArgs e)
    {
        if (active != null) return;
        try
        {
            ChromeNative.Install(store, Environment.ProcessPath!);
            Dialogs.Chrome(this, ChromeNative.DirectoryFor(store), chrome);
        }
        catch (Exception ex) { Tell("无法连接 Chrome。" + ex.Message, true); }
    }

    private void Refresh()
    {
        bool running = active != null;
        var mode = active?.ModeAt(Environment.TickCount64);
        bool resting = mode is SessionKind.ActivityBreak or SessionKind.FreeBreak;
        var sites = active?.Sites ?? draft.Sites;
        var apps = active?.Apps ?? draft.Apps;
        AddSite.Visibility = AddApp.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        ChromeStatus();
        AddSite.IsEnabled = AddApp.IsEnabled = !preparing;
        SiteEmpty.Visibility = sites.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AppEmpty.Visibility = apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SiteRows.ItemsSource = sites.Select(s => new RuleRow(s.Label,
            s.Page is null && s.Scheme.Length > 0 ? s.Detail + " · " + s.Scheme.ToUpperInvariant() : s.Detail, s, running ? "打开" : "移除")).ToArray();
        AppRows.ItemsSource = apps.Select(a => new RuleRow(a.Name, a.Path, a, running ? "打开" : "移除")).ToArray();
        DurationControls.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        DurationControls.IsEnabled = !preparing;
        TimeProgress.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        StatusDot.Fill = Dialogs.Brush(this, running ? "Accent" : "SoftDark");
        ClockText.Foreground = Dialogs.Brush(this, running ? "Accent" : "OnDark");
        MainAction.Style = (Style)FindResource(running ? "DarkButton" : "Primary"); MainAction.MinHeight = 43;
        RulesTab.Content = resting ? "休息" : "白名单";
        RulePane.Visibility = !showHistory && !resting ? Visibility.Visible : Visibility.Collapsed;
        BreakPane.Visibility = !showHistory && resting ? Visibility.Visible : Visibility.Collapsed;
        BreakHeading.Text = mode == SessionKind.FreeBreak ? "电脑已解锁" : "起来走走";
        BreakDescription.Text = mode == SessionKind.FreeBreak ? "可以自由使用应用和网页。休息结束时会提醒你。" :
            "工作窗口已暂时收起。离开屏幕，活动一下身体。";
        BreakAction.Visibility = active?.Kind == SessionKind.Focus || (!running && CompletedFocus != null && MissingReason == null)
            ? Visibility.Visible : Visibility.Collapsed;
        BreakAction.Content = !running ? "选择休息…" : resting ? "提前继续专注" : "活动休息…";
        HistoryPane.Visibility = showHistory ? Visibility.Visible : Visibility.Collapsed;
        RulesTab.BorderBrush = Dialogs.Brush(this, showHistory ? "Paper" : "Ink");
        HistoryTab.BorderBrush = Dialogs.Brush(this, showHistory ? "Ink" : "Paper");
        if (showHistory) DrawHistory();
        UpdateClock();
    }

    private void UpdateClock()
    {
        if (active is {} session)
        {
            long now = Environment.TickCount64;
            var pause = session.PauseAt(now);
            var mode = session.ModeAt(now);
            var remaining = pause == null ? session.RemainingAt(now) : TimeSpan.FromMilliseconds(pause.EndTick - now);
            var deadline = pause == null ? session.Deadline : session.Started.AddMilliseconds(pause.EndTick - session.StartTick);
            ClockText.Text = TimeText(remaining);
            ClockText.FontSize = ClockText.Text.Length > 5 ? 55 : 76;
            bool established = ready?.WaitOne(0) == true;
            StateLabel.Text = ending || remaining == TimeSpan.Zero ? "正在结束本轮" : !established ? "正在切换模式" : mode switch
            { SessionKind.ActivityBreak => "活动休息 · 已锁定", SessionKind.FreeBreak => "自由休息", _ => "专注进行中" };
            TimeProgress.Value = Math.Clamp(1 - remaining.TotalMinutes / (pause?.Minutes ?? session.Minutes), 0, 1);
            TimeCaption.Text = $"剩余时间  /  预计 {deadline.ToLocalTime():HH:mm} 结束";
            SidebarNote.Text = pause != null ? $"专注计时已暂停，休息后继续剩余的 {TimeText(session.RemainingAt(now))}。" : mode switch
            {
                SessionKind.ActivityBreak => "到时自动解锁。提前解锁需要写下理由。",
                SessionKind.FreeBreak => "应用和网页均可自由使用。",
                _ => "白名单已锁定。提前结束需要写下理由。"
            };
            BreakAction.IsEnabled = established && !ending && remaining > TimeSpan.Zero;
            MainAction.Content = session.Kind == SessionKind.FreeBreak ? "结束休息" : session.Kind == SessionKind.ActivityBreak
                ? "提前结束休息…" : pause != null ? "提前结束整轮专注…" : "提前结束…";
            MainAction.IsEnabled = !ending && remaining > TimeSpan.Zero;
            return;
        }
        bool valid = ValidMinutes(out int minutes);
        ClockText.Text = valid ? TimeText(TimeSpan.FromMinutes(minutes)) : "—";
        ClockText.FontSize = ClockText.Text.Length > 5 ? 55 : 76;
        TimeCaption.Text = valid ? $"计划时长  /  现在开始将于 {DateTimeOffset.Now.AddMinutes(minutes):HH:mm} 结束" : "请输入 1 至 1440 分钟";
        StateLabel.Text = preparing ? "正在准备" : "准备专注";
        SidebarNote.Text = MissingReason != null ? "上次中断的理由尚未填写。" : draft.Apps.Count + draft.Sites.Count == 0
            ? "白名单为空，本轮只能使用 FocusLock。" : "开始后，本轮白名单将锁定。";
        MainAction.Content = MissingReason == null ? "开始专注" : "补记中断原因";
        MainAction.IsEnabled = !preparing && (valid || MissingReason != null);
        BreakAction.IsEnabled = !preparing;
        foreach (var b in new[] { ShortPreset, MidPreset, LongPreset })
            b.BorderBrush = Equals(b.Tag, minutes.ToString()) && valid ? Dialogs.Brush(this, "Accent") : Dialogs.Brush(this, "Quiet");
    }

    private void DurationChanged(object sender, TextChangedEventArgs e) { if (initialized) UpdateClock(); }
    private void PresetClick(object sender, RoutedEventArgs e) { if (active == null && sender is Button b) MinutesBox.Text = (string)b.Tag; }
    private void RulesClick(object sender, RoutedEventArgs e) { showHistory = false; Refresh(); }
    private void HistoryClick(object sender, RoutedEventArgs e) { showHistory = true; Refresh(); }

    private void SaveDraft(Preferences next)
    {
        if (active != null || preparing) return;
        if (ValidMinutes(out var m)) next = next with { Minutes = m };
        store.SavePreferences(next); draft = next; Tell(""); Refresh();
    }

    private void AddSiteClick(object sender, RoutedEventArgs e)
    {
        if (active != null || preparing) return;
        try
        {
            var site = Dialogs.Site(this);
            if (site == null) return;
            if (draft.Sites.Contains(site)) { Tell("此网页已经在白名单中。"); return; }
            SaveDraft(draft with { Sites = [.. draft.Sites, site] });
        }
        catch (Exception ex) { Tell(ex.Message, true); }
    }

    private void AddAppClick(object sender, RoutedEventArgs e)
    {
        if (active != null || preparing) return;
        try
        {
            var app = Dialogs.App(this, desktop);
            if (app == null) return;
            if (draft.Apps.Any(a => a.Path.Equals(app.Path, StringComparison.OrdinalIgnoreCase))) { Tell("此应用已经在白名单中。"); return; }
            SaveDraft(draft with { Apps = [.. draft.Apps, app] });
        }
        catch (Exception ex) { Tell(ex.Message, true); }
    }

    private async void RuleClick(object sender, RoutedEventArgs e)
    {
        if (preparing || ending || (active != null && active.ModeAt(Environment.TickCount64) != SessionKind.Focus) || sender is not Button button) return;
        try
        {
            if (active == null)
            {
                if (button.Tag is SiteRule site) SaveDraft(draft with { Sites = draft.Sites.Where(s => s != site).ToList() });
                if (button.Tag is AllowedApp app) SaveDraft(draft with { Apps = draft.Apps.Where(a => a != app).ToList() });
            }
            else if (button.Tag is AllowedApp app) desktop.Open(app);
            else if (button.Tag is SiteRule site) await chrome.Open(site);
        }
        catch (Exception ex) { Tell("无法打开：" + ex.Message, true); }
    }

    private async void MainActionClick(object sender, RoutedEventArgs e)
    {
        if (preparing || ending) return;
        if (active != null) { RequestEnd(false); return; }
        if (MissingReason is {} missing) { Explain(missing); return; }
        if (!ValidMinutes(out var minutes)) return;
        preparing = true; Refresh(); Tell("");
        try
        {
            Guard.Recover(store);
            history = store.History();
            if (history.Any(s => s.Outcome == Outcome.Running) || store.Ids(store.Recovery).Any())
                throw new IOException("上次的窗口正在恢复。请稍后重试。");
            if (MissingReason != null) return;
            foreach (var app in draft.Apps) AppRules.FromPath(app.Path, app.Name, app.AppId);
            if (draft.Sites.Count > 0 && !chrome.Connected)
            {
                ChromeNative.Install(store, Environment.ProcessPath!);
                ChromeNative.OpenChrome();
                for (var attempt = 0; attempt < 24 && !chrome.Connected && !closed; attempt++) await Task.Delay(150);
                if (!chrome.Connected && !closed) Dialogs.Chrome(this, ChromeNative.DirectoryFor(store), chrome);
                if (!chrome.Connected) return;
            }
            if (closed) return;
            draft = draft with { Minutes = minutes };
            store.SavePreferences(draft);
            AttachSession(store.CreateFocus(draft));
        }
        catch (Exception ex)
        {
            Tell("无法开始专注。" + ex.Message, true);
        }
        finally { preparing = false; if (!closed) Refresh(); }
    }

    private void AttachSession(FocusSession session)
    {
        active = session;
        try
        {
            completionNotice?.Close();
            ready = new EventWaitHandle(false, EventResetMode.ManualReset, Guard.Name(session.Id, "ready"));
            changed = new EventWaitHandle(false, EventResetMode.AutoReset, Guard.Name(session.Id, "changed"));
            ApplyMode();
            guard = Guard.Launch(session.Id);
        }
        catch
        {
            try { store.Update(session.Id, s => s.Finish(Outcome.FailedToStart, note: "计时进程未能启动。")); }
            finally { ClearSession(); }
            history = store.History();
            throw;
        }
        showHistory = false;
        history.Insert(0, session);
    }

    private void ApplyMode()
    {
        if (active is not {} session) return;
        appliedMode = session.ModeAt(Environment.TickCount64);
        chrome.SetMode(session, appliedMode);
    }

    private void UpdateFocus(FocusSession session)
    {
        active = session;
        int index = history.FindIndex(s => s.Id == session.Id);
        if (index >= 0) history[index] = session;
        ready!.Reset(); changed!.Set();
        ApplyMode(); showHistory = false; Refresh();
    }

    private void BreakClick(object sender, RoutedEventArgs e) => SelectBreak();

    private void SelectBreak()
    {
        if (preparing || ending || breakWindow != null || reasonWindow != null) return;
        var focus = active;
        var completed = CompletedFocus;
        if (focus == null && (completed == null || MissingReason != null)) return;
        if (focus != null && (focus.Kind != SessionKind.Focus || ready?.WaitOne(0) != true)) return;
        try
        {
            if (focus != null && appliedMode == SessionKind.ActivityBreak)
            {
                var resumed = store.Update(focus.Id, s => s.Outcome == Outcome.Running ? s.ResumeAt(Environment.TickCount64) : s);
                if (resumed.Outcome == Outcome.Running) UpdateFocus(resumed);
                return;
            }
            int minutes = Math.Clamp(draft.BreakMinutes, 1, 1440);
            SessionKind kind = SessionKind.ActivityBreak;
            var picker = Dialogs.Break(this, focus != null, minutes, (selected, duration) => { kind = selected; minutes = duration; });
            breakWindow = picker;
            try { if (picker.ShowDialog() != true) return; } finally { breakWindow = null; }
            if (ending || active?.Id != focus?.Id) return;
            if (draft.BreakMinutes != minutes)
            {
                var next = draft with { BreakMinutes = minutes };
                store.SavePreferences(next); draft = next;
            }
            if (focus != null)
            {
                // The only in-session transition is a locked movement break.
                UpdateFocus(store.Update(focus.Id, s => s.StartMovementPause(minutes, Environment.TickCount64)));
            }
            else
            {
                Guard.Recover(store);
                if (store.Ids(store.Recovery).Any()) throw new IOException("窗口仍在恢复，请稍后重试。");
                AttachSession(store.CreatePostFocusBreak(completed!.Id, kind, minutes));
                Refresh();
            }
            Tell("");
        }
        catch (Exception ex) { Tell(ex.Message, true); Refresh(); }
    }

    private void RequestEnd(bool exitApp)
    {
        if (active is not {} session || ending) return;
        if (session.Kind == SessionKind.FreeBreak)
        {
            try { EndRequested(store.EndFreeBreak(session.Id), exitApp); }
            catch (Exception ex) { Tell(ex.Message, true); }
            return;
        }
        if (reasonWindow != null) { reasonWindow.Activate(); return; }
        reasonWindow = Dialogs.Reason(this, false, reason =>
        {
            try
            {
                EndRequested(store.RequestFinish(session.Id, reason), exitApp);
                return null;
            }
            catch (Exception e) { return "理由未保存，请重试。" + e.Message; }
        }, session.KindName);
        try { reasonWindow.ShowDialog(); } finally { reasonWindow = null; }
    }

    private void EndRequested(FocusSession finished, bool exitApp)
    {
        ending = true; closeAfter = exitApp && finished.Outcome != Outcome.Completed; changed!.Set(); UpdateClock();
    }

    private void Explain(FocusSession session)
    {
        var dialog = Dialogs.Reason(this, true, reason =>
        {
            try { store.ExplainInterruption(session.Id, reason); return null; }
            catch (Exception ex) { return "理由未保存。" + ex.Message; }
        }, session.KindName);
        if (dialog.ShowDialog() == true)
        { history = store.History(); Tell("中断原因已保存。"); Refresh(); }
    }

    private void Tick(object? sender, EventArgs e)
    {
        if (activate.WaitOne(0)) { if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal; Activate(); }
        try
        {
            if (active is {} session && guard != null)
            {
                if (guard.HasExited) { GuardExited(session); return; }
                if (appliedMode != session.ModeAt(Environment.TickCount64))
                {
                    ApplyMode(); Refresh();
                    if (!ending && appliedMode == SessionKind.Focus && session.Remaining > TimeSpan.Zero)
                        Announce(new CompletionNotice("休息结束", $"已继续专注，还剩 {TimeText(session.Remaining)}"));
                }
                if (Environment.TickCount64 - lastStatus >= 1000)
                {
                    lastStatus = Environment.TickCount64;
                    var file = Guard.WarningFile(store, session.Id);
                    string? warning = File.Exists(file) ? Store.Read<string>(file) : null;
                    if (warning != displayedWarning) { displayedWarning = warning; Tell(warning ?? "", warning != null); }
                }
            }
            else if (retryRestore && Environment.TickCount64 >= nextRestore)
            {
                nextRestore = Environment.TickCount64 + 5000;
                Guard.Recover(store); retryRestore = store.Ids(store.Recovery).Any();
                if (!retryRestore) Tell("已恢复上次暂时无响应的窗口。");
            }
            UpdateClock();
        }
        catch (Exception ex) { Tell(ex.Message, true); }
    }

    private void GuardExited(FocusSession session)
    {
        bool restored = false;
        FocusSession? result = null;
        string? issue = null;
        try { restored = new WindowJournal(store, session.Id).Restore(); }
        catch (Exception e) { issue = "窗口恢复需要重试。" + e.Message; }
        try
        {
            result = store.Update(session.Id, s => s.Outcome != Outcome.Running ? s : s.Remaining == TimeSpan.Zero
                ? s.Finish(Outcome.Completed) : s.Finish(Outcome.Interrupted, note: "窗口管理进程意外结束。"));
            File.Delete(Guard.WarningFile(store, session.Id));
        }
        catch (Exception e) { issue = "会话记录暂时无法同步。" + e.Message; }
        bool completed = result?.Outcome == Outcome.Completed || (result == null && !ending && session.Remaining == TimeSpan.Zero);
        breakWindow?.Close(); reasonWindow?.Close();
        ClearSession();
        if (completed)
        {
            var finished = result ?? session;
            Announce(new CompletionNotice(finished, () =>
            {
                if (active != null || CompletedFocus?.Id != finished.Id) return;
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Activate(); SelectBreak();
            }));
        }
        retryRestore = !restored || result == null;
        history = store.History();
        Tell(issue ?? (!restored ? "部分窗口仍在响应，FocusLock 会继续恢复。" : result?.Outcome switch
        {
            Outcome.Completed => session.Kind == SessionKind.Focus ? "本轮专注已完成。可以选择休息模式。" : "休息结束，可以开始下一轮专注。",
            Outcome.EarlyExit => session.Kind == SessionKind.FreeBreak ? "自由休息已结束。" : "退出理由已保存，窗口已恢复。",
            _ => $"本轮{session.KindName}意外中断。"
        }), !restored || issue != null);
        Refresh();
        if (closeAfter) { closeAfter = false; Close(); }
    }

    private void Announce(CompletionNotice notice)
    {
        completionNotice?.Close();
        completionNotice = notice;
        notice.Closed += (_, _) => { if (completionNotice == notice) completionNotice = null; };
        notice.Announce();
    }

    private void ClearSession()
    {
        active = null; appliedMode = null; ending = false; displayedWarning = null;
        guard?.Dispose(); guard = null;
        ready?.Dispose(); ready = null; changed?.Dispose(); changed = null;
        chrome.SetMode(null, null);
    }

    private void DrawHistory()
    {
        HistoryStack.Children.Clear();
        if (history.Count == 0)
        {
            HistoryStack.Children.Add(Dialogs.Text("还没有专注记录", 22));
            HistoryStack.Children.Add(Dialogs.Text("完成时间和提前退出的理由会保存在这里。", 13)); return;
        }
        foreach (var s in history)
        {
            var block = new StackPanel { Margin = new Thickness(0, 0, 0, 11) };
            string status = s.Outcome switch { Outcome.Completed => "已完成", Outcome.EarlyExit => "提前结束", Outcome.Interrupted => "意外中断", Outcome.FailedToStart => "未能开始", _ => "进行中" };
            var head = Dialogs.Text($"{s.KindName}  ·  {status}  ·  {s.Minutes} 分钟", 17); head.FontWeight = FontWeights.SemiBold; block.Children.Add(head);
            string timing = $"{s.Started.ToLocalTime():yyyy-MM-dd HH:mm:ss} 开始";
            if (s.Ended is {} end) timing += $"  /  {end.ToLocalTime():HH:mm:ss} " + (s.Outcome == Outcome.Interrupted ? "记录中断" : "结束");
            var time = Dialogs.Text(timing, 12); time.Foreground = Dialogs.Brush(this, "Quiet"); block.Children.Add(time);
            if (s.Pauses.Count > 0)
            {
                long ms = s.Pauses.Sum(p => s.Outcome == Outcome.Running ? p.ElapsedAt(Environment.TickCount64) : p.EndTick - p.StartTick);
                block.Children.Add(Dialogs.Text($"中途活动休息 {s.Pauses.Count} 次，合计 {TimeText(TimeSpan.FromMilliseconds(ms))}。", 12));
            }
            if (!string.IsNullOrWhiteSpace(s.Note)) block.Children.Add(Dialogs.Text(s.Note, 12));
            if (!string.IsNullOrWhiteSpace(s.Reason)) block.Children.Add(new TextBox
            {
                Text = s.Reason, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0),
                Background = Brushes.Transparent, Padding = new Thickness(0), Margin = new Thickness(0, 0, 0, 5)
            });
            if (s.NeedsExplanation)
            {
                var button = Dialogs.Button("补记理由", (_, _) => Explain(s)); button.HorizontalAlignment = HorizontalAlignment.Left;
                button.Margin = new Thickness(0, 2, 0, 2); block.Children.Add(button);
            }
            HistoryStack.Children.Add(new Border { BorderBrush = Dialogs.Brush(this, "Rule"), BorderThickness = new Thickness(0, 0, 0, 1),
                Margin = new Thickness(0, 0, 0, 13), Child = block });
        }
    }

    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (active != null)
        {
            e.Cancel = true;
            if (!ending) Dispatcher.BeginInvoke(() => RequestEnd(true));
        }
        else if (initialized && ValidMinutes(out int minutes) && minutes != draft.Minutes)
        {
            try { store.SavePreferences(draft with { Minutes = minutes }); } catch (Exception ex) { e.Cancel = true; Tell(ex.Message, true); }
        }
    }

    private void WindowClosed(object? sender, EventArgs e)
    {
        closed = true; timer.Stop(); activate.Dispose(); completionNotice?.Close(); chrome.Dispose();
    }
}
