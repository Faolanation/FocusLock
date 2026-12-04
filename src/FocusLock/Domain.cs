using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace FocusLock;

public sealed record AllowedApp(string Path, string Name, string? AppId = null);
public sealed record SiteRule(string Host, string Scheme, int Port, bool Subdomains, string? Page, string StartUrl)
{
    [JsonIgnore] public string Label => Subdomains ? "*." + Host : Page is null ? new Uri(StartUrl).Authority : StartUrl;
    [JsonIgnore] public string Detail => Subdomains ? "仅子域名" : Page is null ? "整站" : "指定网页";

    public static SiteRule Parse(string input)
    {
        var value = input.Trim();
        if (value.Length is 0 or > 2048 || value.Any(char.IsWhiteSpace) || value.Contains('\\') || value.Any(char.IsControl))
            throw new FormatException("请输入有效的域名或完整网页地址。");
        bool wildcard = value.StartsWith("*.", StringComparison.Ordinal);
        if (wildcard) value = value[2..];
        bool explicitScheme = value.Contains("://", StringComparison.Ordinal);
        if (value.Contains('*') || (wildcard && (explicitScheme || value.IndexOfAny(['/', '?', '#', ':']) >= 0)))
            throw new FormatException("子域名规则请使用 *.example.com 的写法。");
        if (!Uri.TryCreate(explicitScheme ? value : "https://" + value, UriKind.Absolute, out var uri) || !WebAddress(uri))
            throw new FormatException("只接受 HTTP、HTTPS 域名或网页地址。");
        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0 || (wildcard && (uri.HostNameType != UriHostNameType.Dns || !host.Contains('.'))))
            throw new FormatException("请填写完整域名。");
        var page = uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 ? uri.PathAndQuery + uri.Fragment : null;
        // A bare hostname admits the standard ports of both HTTP and HTTPS. An explicit URL pins its origin.
        var scheme = explicitScheme ? uri.Scheme : "";
        int port = !explicitScheme && uri.IsDefaultPort ? -1 : uri.Port;
        return new SiteRule(host, scheme, port, wildcard, page, uri.AbsoluteUri);
    }

    public static bool WebAddress(Uri uri) => uri.IsAbsoluteUri && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
        && uri.UserInfo.Length == 0 && uri.HostNameType is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6;

    public bool Allows(Uri uri)
    {
        if (!WebAddress(uri) || (Scheme.Length > 0 && uri.Scheme != Scheme) || (Port == -1 ? !uri.IsDefaultPort : uri.Port != Port))
            return false;
        var host = uri.IdnHost.TrimEnd('.');
        bool hostMatches = Subdomains ? host.EndsWith("." + Host, StringComparison.OrdinalIgnoreCase)
                                      : host.Equals(Host, StringComparison.OrdinalIgnoreCase);
        if (!hostMatches || Page is null) return hostMatches;
        return string.Equals(Page, uri.PathAndQuery + uri.Fragment, StringComparison.Ordinal);
    }

    public static bool Allows(IEnumerable<SiteRule> sites, string? target) =>
        Uri.TryCreate(target, UriKind.Absolute, out var uri) && sites.Any(site => site.Allows(uri));
}

public sealed record Preferences(int Minutes, List<AllowedApp> Apps, List<SiteRule> Sites)
{
    public static Preferences Default => new(25, [], []);
    public int BreakMinutes { get; init; } = 5;
}

public enum Outcome { Running, Completed, EarlyExit, Interrupted, FailedToStart }
public enum SessionKind { Focus, ActivityBreak, FreeBreak }
public sealed record MovementPause(long StartTick, int Minutes, long? ResumedTick = null)
{
    [JsonIgnore] public long EndTick => ResumedTick ?? StartTick + Minutes * 60000L;
    public bool ActiveAt(long tick) => tick >= StartTick && tick < EndTick;
    public long ElapsedAt(long tick) => Math.Clamp(tick - StartTick, 0, EndTick - StartTick);
}

public sealed record FocusSession(Guid Id, DateTimeOffset Started, long StartTick, int Minutes, List<AllowedApp> Apps,
    List<SiteRule> Sites, Outcome Outcome = Outcome.Running, DateTimeOffset? Ended = null, string? Reason = null, string? Note = null)
{
    public SessionKind Kind { get; init; } = SessionKind.Focus;
    public Guid? AfterFocusId { get; init; }
    public List<MovementPause> Pauses { get; init; } = [];
    [JsonIgnore] public bool NeedsExplanation => Outcome == Outcome.Interrupted && Kind != SessionKind.FreeBreak && string.IsNullOrWhiteSpace(Reason);
    [JsonIgnore] public string KindName => Kind switch { SessionKind.ActivityBreak => "活动休息", SessionKind.FreeBreak => "自由休息", _ => "专注" };
    [JsonIgnore] public DateTimeOffset Deadline => Started.AddMinutes(Minutes).AddMilliseconds(Pauses.Sum(p => p.EndTick - p.StartTick));
    [JsonIgnore] public TimeSpan Remaining => RemainingAt(Environment.TickCount64);
    public TimeSpan RemainingAt(long tick) => TimeSpan.FromMilliseconds(Math.Clamp(
        Minutes * 60000L - (tick - StartTick) + Pauses.Sum(p => p.ElapsedAt(tick)), 0L, Minutes * 60000L));
    public MovementPause? PauseAt(long tick) => Pauses.LastOrDefault() is {} last && last.ActiveAt(tick) ? last : null;
    public SessionKind ModeAt(long tick) => PauseAt(tick) == null ? Kind : SessionKind.ActivityBreak;

    public static FocusSession Begin(Preferences preferences) =>
        new(Guid.NewGuid(), DateTimeOffset.UtcNow, Environment.TickCount64, preferences.Minutes, [.. preferences.Apps], [.. preferences.Sites]);
    public FocusSession StartPostFocusBreak(SessionKind kind, int minutes)
    {
        if (Kind != SessionKind.Focus || Outcome != Outcome.Completed || kind is not (SessionKind.ActivityBreak or SessionKind.FreeBreak))
            throw new InvalidOperationException("请先完成本轮专注，再选择休息模式。");
        ValidateBreakLength(minutes);
        return new FocusSession(Guid.NewGuid(), DateTimeOffset.UtcNow, Environment.TickCount64, minutes, [], []) { Kind = kind, AfterFocusId = Id };
    }

    public FocusSession StartMovementPause(int minutes, long tick)
    {
        ValidateBreakLength(minutes);
        if (Kind != SessionKind.Focus || Outcome != Outcome.Running || PauseAt(tick) != null || RemainingAt(tick) == TimeSpan.Zero)
            throw new InvalidOperationException("本轮状态已更新，请查看当前计时。");
        return this with { Pauses = [.. Pauses, new MovementPause(tick, minutes)] };
    }

    private static void ValidateBreakLength(int minutes)
    {
        if (minutes is < 1 or > 1440) throw new ArgumentOutOfRangeException(nameof(minutes), "休息时长须为 1 至 1440 分钟。");
    }

    public FocusSession ResumeAt(long tick)
    {
        if (PauseAt(tick) is not {} pause) return this;
        var pauses = new List<MovementPause>(Pauses) { [Pauses.Count - 1] = pause with { ResumedTick = tick } };
        return this with { Pauses = pauses };
    }

    public FocusSession Finish(Outcome result, string? reason = null, string? note = null)
    {
        var final = result == Outcome.Completed ? this : ResumeAt(Environment.TickCount64);
        return final with { Outcome = result, Ended = result == Outcome.Completed ? final.Deadline : DateTimeOffset.UtcNow, Reason = reason, Note = note };
    }
}

public static class ExitReason
{
    public const int Minimum = 15;
    public static int Count(string value) => value.EnumerateRunes().Count(Rune.IsLetterOrDigit);
    public static string? Problem(string value)
    {
        if (value.Length > 2000) return "请将理由控制在 2000 个字符内。";
        if (Count(value) < Minimum) return "请至少写 15 个汉字、字母或数字。";
        if (value.EnumerateRunes().Where(Rune.IsLetterOrDigit).Select(Rune.ToLowerInvariant).Distinct().Take(5).Count() < 5)
            return "请用至少 5 种不同的汉字、字母或数字，具体说明原因。";
        return null;
    }
}

public static class AppRules
{
    private static readonly HashSet<string> BrowserNames = new(StringComparer.OrdinalIgnoreCase)
    { "chrome", "chrome_proxy", "msedge", "msedge_proxy", "msedgewebview2", "firefox", "librewolf", "waterfox", "zen", "brave",
      "vivaldi", "opera", "opera_gx", "arc", "chromium", "iexplore", "thorium", "floorp", "browser", "360se", "360chrome", "qqbrowser" };
    private static readonly Lazy<HashSet<string>> Registered = new(RegisteredBrowsers);
    public static bool IsBrowser(string path) =>
        BrowserNames.Contains(Path.GetFileNameWithoutExtension(path)) || Registered.Value.Contains(path);
    private static HashSet<string> RegisteredBrowsers()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        foreach (var keyName in new[] { @"SOFTWARE\Clients\StartMenuInternet", @"SOFTWARE\WOW6432Node\Clients\StartMenuInternet" })
        {
            try
            {
                using var root = hive.OpenSubKey(keyName);
                foreach (var name in root?.GetSubKeyNames() ?? [])
                {
                    using var command = root!.OpenSubKey(name + @"\shell\open\command");
                    if (command?.GetValue("") is not string cmd) continue;
                    cmd = Environment.ExpandEnvironmentVariables(cmd.Trim());
                    var end = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                    if (end >= 0) paths.Add(cmd[..(end + 4)].Trim('"'));
                }
            }
            catch (System.Security.SecurityException) { }
        }
        return paths;
    }

    public static AllowedApp FromPath(string value, string? label = null, string? appId = null)
    {
        string path = Path.GetFullPath(value);
        if (!File.Exists(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) throw new FormatException("请选择已安装应用的 .exe 文件。");
        if (IsBrowser(path)) throw new FormatException("请把网址加入网页白名单。FocusLock 会在已连接的 Chrome 中放行这些网页。");
        if (Path.GetFileName(path).Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("请选择已打开的具体应用窗口。");
        return new AllowedApp(path, string.IsNullOrWhiteSpace(label) ? Path.GetFileNameWithoutExtension(path) : label.Trim(), appId);
    }
}
