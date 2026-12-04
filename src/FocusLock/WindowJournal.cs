using System.IO;

namespace FocusLock;

internal sealed record HiddenWindow(long Handle, uint Pid, bool ReturnToFocus = false);

internal sealed class WindowJournal(Store store, Guid id)
{
    private readonly string marker = "FocusLock.Window." + id.ToString("N");
    private readonly string path = store.JournalPath(id);
    private Dictionary<long, HiddenWindow> entries = [];
    public string? Warning { get; private set; }

    public void Hide(List<Surface> surfaces, IReadOnlySet<string> focusApps)
    {
        Warning = null;
        bool changed = false;
        var targets = new List<Surface>();
        foreach (var s in surfaces)
        {
            if (Win.Pid(s.Handle) != s.OwnerPid) continue;
            bool marked = Win.GetProp(s.Handle, marker) != 0;
            if (!marked && !Win.SetProp(s.Handle, marker, 1))
            {
                if (Win.IsWindowVisible(s.Handle) && Win.Title(s.Handle).Length != 0)
                    Warning ??= "Windows 权限限制了一个窗口：" + (s.Path.Length == 0 ? s.Class : Path.GetFileName(s.Path));
                continue;
            }
            bool returnToFocus = focusApps.Contains(s.Path);
            if (!marked || !entries.TryGetValue(s.Handle, out var old) || old.Pid != s.OwnerPid || old.ReturnToFocus != returnToFocus)
            {
                entries[s.Handle] = new HiddenWindow(s.Handle, s.OwnerPid, returnToFocus);
                changed = true;
            }
            targets.Add(s);
        }
        // Write-ahead: no visibility change until every handle in this batch can be recovered.
        if (changed) Store.Write(path, entries.Values.ToArray());
        foreach (var s in targets)
            if (Win.GetProp(s.Handle, marker) != 0 && Win.Pid(s.Handle) == s.OwnerPid && !Win.Visible(s.Handle, false))
                Warning ??= "有窗口暂时无法隐藏，FocusLock 将继续重试。";
    }

    public bool Restore(bool focusAppsOnly = false, Func<nint, bool>? extra = null)
    {
        if (!File.Exists(path)) return true;
        var saved = Store.Read<List<HiddenWindow>>(path);
        bool Matches(HiddenWindow item) => Win.Pid((nint)item.Handle) == item.Pid && Win.GetProp((nint)item.Handle, marker) != 0;
        var valid = saved.Where(Matches).ToList();
        bool Eligible(HiddenWindow item) => !focusAppsOnly || item.ReturnToFocus || extra?.Invoke((nint)item.Handle) == true;
        var kept = valid.Where(item => !Eligible(item)).ToList();
        var pending = valid.Where(Eligible).ToList();
        // Enqueue a show even if a previously posted hide has not reached its target thread yet.
        foreach (var item in pending) Win.Visible((nint)item.Handle, true);
        for (int attempt = 0; pending.Count > 0 && attempt < 18; attempt++)
        {
            Thread.Sleep(35);
            pending.RemoveAll(item =>
            {
                if (!Matches(item)) return true;
                if (!Win.IsWindowVisible((nint)item.Handle)) return false;
                Win.RemoveProp((nint)item.Handle, marker);
                return true;
            });
            if (attempt % 4 == 3) foreach (var item in pending) Win.Visible((nint)item.Handle, true);
        }
        kept.AddRange(pending);
        if (kept.Count == 0) File.Delete(path);
        else if (kept.Count != saved.Count) Store.Write(path, kept);
        entries = kept.ToDictionary(item => item.Handle);
        return pending.Count == 0;
    }
}
