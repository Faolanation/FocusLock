using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Windows.Threading;

namespace FocusLock;

internal sealed class ChromeLink : IDisposable
{
    private sealed class Client(NamedPipeServerStream pipe)
    {
        public readonly NamedPipeServerStream Pipe = pipe;
        public readonly SemaphoreSlim Writer = new(1);
        public readonly HashSet<nint> Windows = [];
        public bool Ready;
        public bool RulesFailed;
    }
    private readonly List<Client> clients = [];
    private readonly CancellationTokenSource closing = new();
    private readonly string pipeName;
    private FocusSession? active;
    private Guid revision = Guid.NewGuid();
    private string mode = "idle";
    private Client? preferred;
    public bool Connected => clients.Count != 0;
    public bool RulesFailed => clients.Count != 0 && clients.All(c => c.RulesFailed);
    public event Action? Changed;

    public ChromeLink(Dispatcher dispatcher, Store store)
    {
        pipeName = ChromeNative.PipeName(store.Root);
        dispatcher.BeginInvoke(Listen);
    }

    private async void Listen()
    {
        while (!closing.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(closing.Token);
                _ = Serve(new Client(pipe)); pipe = null;
            }
            catch (OperationCanceledException) { break; }
            catch (IOException) { if (!closing.IsCancellationRequested) await Task.Delay(300); }
            finally { pipe?.Dispose(); }
        }
    }

    private async Task Serve(Client client)
    {
        try
        {
            var first = await ChromeNative.Read(client.Pipe, closing.Token);
            if (first == null || first.Value.GetProperty("type").GetString() != "hello" || first.Value.GetProperty("protocol").GetInt32() != 1) return;
            clients.Add(client); Changed?.Invoke();
            await Send(client, State());
            while (await ChromeNative.Read(client.Pipe, closing.Token) is {} msg)
            {
                string? kind = msg.GetProperty("type").GetString();
                if (kind == "foreground") { preferred = client; continue; }
                if (msg.GetProperty("revision").GetString() != revision.ToString("N") || mode != "focus" || active == null) continue;
                if (kind == "error")
                {
                    Revoke(client); client.RulesFailed = true; WakeGuard(); Changed?.Invoke(); continue;
                }
                if (kind != "ready") continue;
                var previous = client.Windows.ToHashSet();
                foreach (var win in msg.GetProperty("windows").EnumerateArray())
                {
                    nint hwnd = (nint)win.GetProperty("handle").GetInt64();
                    if (!ChromeNative.Approve(hwnd, win.GetProperty("proof").GetInt32(), active.Id)) continue;
                    client.Windows.Add(hwnd); previous.Remove(hwnd);
                }
                foreach (nint h in previous) { Win.RemoveProp(h, ChromeNative.ApprovalKey(active.Id)); client.Windows.Remove(h); }
                client.Ready = client.Windows.Count > 0;
                if (client.Ready && client.RulesFailed) { client.RulesFailed = false; Changed?.Invoke(); }
                WakeGuard();
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or JsonException or InvalidOperationException or KeyNotFoundException) { }
        finally
        {
            Revoke(client);
            clients.Remove(client); if (client == preferred) preferred = null;
            client.Pipe.Dispose();
            WakeGuard(); if (!closing.IsCancellationRequested) Changed?.Invoke();
        }
    }

    private object State() => new { type = "state", revision = revision.ToString("N"), mode,
        sites = (active?.Sites ?? []).Select(s => new { host = s.Host, scheme = s.Scheme, port = s.Port, subdomains = s.Subdomains, page = s.Page, startUrl = s.StartUrl, label = s.Label }) };

    private static async Task Send(Client client, object value)
    {
        await client.Writer.WaitAsync();
        try { await ChromeNative.Write(client.Pipe, value); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { client.Pipe.Dispose(); }
        finally { client.Writer.Release(); }
    }

    private void Revoke(Client client)
    {
        if (active != null) foreach (nint h in client.Windows) Win.RemoveProp(h, ChromeNative.ApprovalKey(active.Id));
        client.Windows.Clear(); client.Ready = false; client.RulesFailed = false;
    }
    private void WakeGuard()
    {
        if (active != null && EventWaitHandle.TryOpenExisting(Guard.Name(active.Id, "chrome"), out var guardEvent))
            using (guardEvent) guardEvent.Set();
    }
    public void SetMode(FocusSession? session, SessionKind? kind)
    {
        string next = kind switch { SessionKind.Focus when session?.Sites.Count > 0 => "focus",
            SessionKind.ActivityBreak or SessionKind.Focus => "lock", _ => "idle" };
        if (active?.Id == session?.Id && next == mode) return;
        foreach (var c in clients) Revoke(c);
        WakeGuard(); active = session; mode = next; revision = Guid.NewGuid();
        var state = State();
        foreach (var c in clients.ToArray()) _ = Send(c, state);
    }
    public async Task Open(SiteRule site)
    {
        if (mode != "focus") return;
        var target = preferred is { Ready: true } ? preferred : clients.FirstOrDefault(c => c.Ready) ?? clients.FirstOrDefault();
        if (target == null) throw new InvalidOperationException("请在平时使用的 Chrome 配置中启用 FocusLock 扩展。");
        await Send(target, new { type = "open", revision = revision.ToString("N"), url = site.Subdomains ? null : site.StartUrl });
    }
    public void Dispose()
    {
        closing.Cancel();
        foreach (var c in clients.ToArray()) { Revoke(c); c.Pipe.Dispose(); }
        WakeGuard();
    }
}
