using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FocusLock;

public sealed class Store
{
    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };
    public string Root { get; }
    public string Sessions => Path.Combine(Root, "sessions");
    public string Recovery => Path.Combine(Root, "recovery");
    public int UnreadableHistory { get; private set; }
    public static Store ForUser()
    {
        var local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (string.IsNullOrEmpty(local) || !Path.IsPathFullyQualified(local))
            local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new Store(Path.Combine(local, "FocusLock"));
    }
    public Store(string root)
    {
        Root = root;
        Directory.CreateDirectory(Sessions);
        Directory.CreateDirectory(Recovery);
    }
    public string SessionPath(Guid id) => Path.Combine(Sessions, id.ToString("N") + ".json");
    public string JournalPath(Guid id) => Path.Combine(Recovery, id.ToString("N") + ".json");
    private string PreferencesPath => Path.Combine(Root, "settings.json");

    public static T Read<T>(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonSerializer.Deserialize<T>(file, Json) ?? throw new InvalidDataException("文件内容为空。");
    }

    public static void Write<T>(string path, T value)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(file, value, Json);
                file.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public Preferences LoadPreferences() => File.Exists(PreferencesPath) ? Read<Preferences>(PreferencesPath) : Preferences.Default;
    public void SavePreferences(Preferences preferences) => Write(PreferencesPath, preferences);
    public FocusSession Get(Guid id) => Read<FocusSession>(SessionPath(id));
    public void Create(FocusSession session) => Write(SessionPath(session.Id), session);
    public FocusSession CreateFocus(Preferences settings) => StartExclusive(_ => FocusSession.Begin(settings));
    public FocusSession CreatePostFocusBreak(Guid focusId, SessionKind kind, int minutes) => StartExclusive(sessions =>
    {
        var focus = sessions.FirstOrDefault(s => s.Kind == SessionKind.Focus);
        if (focus == null || focus.Id != focusId)
            throw new InvalidOperationException("请先完成当前专注，再选择休息模式。");
        return focus.StartPostFocusBreak(kind, minutes);
    });
    private FocusSession StartExclusive(Func<List<FocusSession>, FocusSession> build)
    {
        using var gate = new Mutex(false, Program.InstanceName + ".start");
        try { gate.WaitOne(); } catch (AbandonedMutexException) { }
        try
        {
            var sessions = History();
            if (sessions.Any(s => s.Outcome == Outcome.Running || s.NeedsExplanation))
                throw new InvalidOperationException("请先结束当前计时，或补记上轮的中断原因。");
            var session = build(sessions);
            Create(session);
            return session;
        }
        finally { gate.ReleaseMutex(); }
    }
    public IEnumerable<Guid> Ids(string directory) => Directory.EnumerateFiles(directory, "*.json")
        .Select(p => Guid.TryParseExact(Path.GetFileNameWithoutExtension(p), "N", out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty);

    public List<FocusSession> History()
    {
        var sessions = new List<FocusSession>();
        UnreadableHistory = 0;
        foreach (var id in Ids(Sessions))
        {
            try { sessions.Add(Get(id)); }
            catch (Exception e) when (e is JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
            { UnreadableHistory++; }
        }
        return sessions.OrderByDescending(s => s.Started).ToList();
    }

    public FocusSession Update(Guid id, Func<FocusSession, FocusSession> edit)
    {
        using var gate = new Mutex(false, @"Local\FocusLock.record." + id.ToString("N"));
        try { gate.WaitOne(); } catch (AbandonedMutexException) { }
        try
        {
            var previous = Get(id);
            var next = edit(previous);
            if (next != previous) Write(SessionPath(id), next);
            return next;
        }
        finally { gate.ReleaseMutex(); }
    }

    public FocusSession RequestFinish(Guid id, string reason)
    {
        string clean = reason.Trim();
        if (ExitReason.Problem(clean) is string problem) throw new ArgumentException(problem);
        return Update(id, s => s.Outcome != Outcome.Running ? s : s.Remaining == TimeSpan.Zero
            ? s.Finish(Outcome.Completed) : s.Finish(Outcome.EarlyExit, clean));
    }

    public FocusSession ExplainInterruption(Guid id, string reason)
    {
        string clean = reason.Trim();
        if (ExitReason.Problem(clean) is string problem) throw new ArgumentException(problem);
        return Update(id, s => s.Outcome == Outcome.Interrupted && string.IsNullOrWhiteSpace(s.Reason) ? s with { Reason = clean } : s);
    }

    public FocusSession EndFreeBreak(Guid id) => Update(id, s =>
    {
        if (s.Kind != SessionKind.FreeBreak) throw new InvalidOperationException("当前为锁定模式。");
        return s.Outcome != Outcome.Running ? s : s.Finish(s.Remaining == TimeSpan.Zero ? Outcome.Completed : Outcome.EarlyExit);
    });
}
