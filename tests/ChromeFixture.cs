using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace FocusLock.Checks;

// The desktop-only suite drives the same native transport. The release suite runs the real extension.
internal sealed class TestChromeLink : IDisposable
{
    private readonly NamedPipeClientStream pipe;
    public volatile string Mode = "", Opened = "";
    public TestChromeLink(Store store)
    {
        pipe = new NamedPipeClientStream(".", ChromeNative.PipeName(store.Root), PipeDirection.InOut, PipeOptions.Asynchronous);
        _ = Task.Run(async () =>
        {
            try
            {
                await pipe.ConnectAsync(5000); await ChromeNative.Write(pipe, new { type = "hello", protocol = 1 });
                while (await ChromeNative.Read(pipe) is {} frame)
                {
                    if (frame.GetProperty("type").GetString() == "state") Mode = frame.GetProperty("mode").GetString()!;
                    else Opened = frame.GetProperty("url").GetString()!;
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
        });
    }
    public void Dispose() => pipe.Dispose();
}

internal sealed class ChromeFixture : IDisposable
{
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(4), BaseAddress = null };
    private readonly string profile;
    private readonly Process chrome;
    private const string keyName = @"Software\Google\Chrome\NativeMessagingHosts\com.focuslock.chrome";
    private readonly string? priorManifest;
    private readonly string testManifest;
    private Uri? endpoint;
    private Uri? browserEndpoint;
    private readonly string executable;
    public ChromeFixture(string parent, string host, string localData, string[]? extraFlags = null, bool headless = false)
    {
        if (!headless) PrivateDesktop.Require();
        executable = Environment.GetEnvironmentVariable("FOCUSLOCK_CHROME_TEST_EXE") ?? throw new Exception("Set FOCUSLOCK_CHROME_TEST_EXE to chrome.exe from Chrome for Testing.");
        profile = Path.Combine(parent, "temporary-chrome-profile");
        string installData = Path.Combine(parent, "chrome-native");
        var system = new Store(Path.Combine(installData, "FocusLock"));
        testManifest = Path.Combine(system.Root, "chrome-native.json");
        using (var key = Registry.CurrentUser.OpenSubKey(keyName)) priorManifest = key?.GetValue("") as string;
        try
        {
            // Load the extension shipped inside the executable under test.
            var install = new ProcessStartInfo(host) { UseShellExecute = false, CreateNoWindow = true };
            install.ArgumentList.Add("--install-chrome-host");
            install.Environment["LOCALAPPDATA"] = installData;
            using var installer = Process.Start(install)!;
            if (!installer.WaitForExit(15000) || installer.ExitCode != 0 || !File.Exists(testManifest))
                throw new Exception("Could not install the packaged browser extension in the test directory.");
            var start = new ProcessStartInfo(executable) { UseShellExecute = false };
            start.Environment["LOCALAPPDATA"] = localData;
            if (headless) start.ArgumentList.Add("--headless=new");
            foreach (string arg in new[] { "--no-first-run", "--no-default-browser-check", "--no-proxy-server", "--disable-sync", "--disable-background-networking",
                "--disable-default-apps", "--disable-component-update", "--enable-automation", "--disable-renderer-backgrounding",
                "--disable-backgrounding-occluded-windows", "--disable-background-timer-throttling", "--remote-debugging-address=127.0.0.1", "--remote-debugging-port=0",
                "--enable-logging", "--log-file=" + Path.Combine(parent, "chrome-test.log"), "--user-data-dir=" + profile,
                "--disable-extensions-except=" + ChromeNative.DirectoryFor(system),
                "--load-extension=" + ChromeNative.DirectoryFor(system) }) start.ArgumentList.Add(arg);
            foreach (var flag in extraFlags ?? []) start.ArgumentList.Add(flag);
            start.ArgumentList.Add("about:blank");
            chrome = Process.Start(start)!;
        }
        catch { RestoreRegistration(); throw; }
    }
    private void RestoreRegistration()
    {
        using var key = Registry.CurrentUser.OpenSubKey(keyName, writable: true);
        if (key?.GetValue("") as string != testManifest) return;
        if (priorManifest != null) key.SetValue("", priorManifest);
        else { key.DeleteValue(""); key.Close(); Registry.CurrentUser.DeleteSubKey(keyName, false); }
    }
    public bool Listening()
    {
        if (endpoint != null) return true;
        string port = Path.Combine(profile, "DevToolsActivePort");
        if (!File.Exists(port)) return false;
        try
        {
            var lines = File.ReadAllLines(port);
            if (lines.Length < 2 || !int.TryParse(lines[0], out int number)) return false;
            endpoint = new Uri("http://127.0.0.1:" + number);
            browserEndpoint = new Uri("ws://127.0.0.1:" + number + lines[1]); return true;
        }
        catch (IOException) { return false; }
    }
    private JsonElement Targets() => JsonSerializer.Deserialize<JsonElement>(http.GetStringAsync(new Uri(endpoint!, "/json/list")).GetAwaiter().GetResult());
    public string TestTargets() => string.Join(", ", Targets().EnumerateArray().Select(t => t.GetProperty("type").GetString() + " " + t.GetProperty("url").GetString()));
    public string? Target(string url) => Targets().EnumerateArray().FirstOrDefault(t => t.GetProperty("url").GetString() == url) is { ValueKind:JsonValueKind.Object } match
        ? match.GetProperty("id").GetString() : null;
    public string NewTab(string url)
    {
        using var reply = http.PutAsync(new Uri(endpoint!, "/json/new?" + Uri.EscapeDataString(url)), null).GetAwaiter().GetResult();
        return JsonSerializer.Deserialize<JsonElement>(reply.Content.ReadAsStringAsync().GetAwaiter().GetResult()).GetProperty("id").GetString()!;
    }
    public JsonElement Eval(string id, string expression)
    {
        var target = Targets().EnumerateArray().First(t => t.GetProperty("id").GetString() == id);
        var result = Call(new Uri(target.GetProperty("webSocketDebuggerUrl").GetString()!), "Runtime.evaluate",
            new { expression, returnByValue = true, awaitPromise = true }).GetAwaiter().GetResult();
        if (result.TryGetProperty("exceptionDetails", out _)) throw new Exception(result.ToString());
        return result.GetProperty("result").TryGetProperty("value", out var value) ? value : default;
    }
    private static async Task<JsonElement> Call(Uri endpoint, string method, object parameters)
    {
        using var socket = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(7000); var ct = timeout.Token;
        await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
        var request = JsonSerializer.SerializeToUtf8Bytes(new { id = 1, method, @params = parameters });
        await socket.SendAsync(request.AsMemory(), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        var bytes = new byte[16384];
        while (true)
        {
            using var buffer = new MemoryStream();
            ValueWebSocketReceiveResult part;
            do
            {
                part = await socket.ReceiveAsync(bytes.AsMemory(), ct).ConfigureAwait(false);
                if (part.MessageType == WebSocketMessageType.Close) throw new IOException("Closed test target.");
                buffer.Write(bytes, 0, part.Count);
            } while (!part.EndOfMessage);
            var response = JsonSerializer.Deserialize<JsonElement>(buffer.ToArray());
            if (!response.TryGetProperty("id", out _)) continue;
            if (!response.TryGetProperty("result", out var result)) throw new Exception(response.ToString());
            return result;
        }
    }
    public nint BrowserWindow()
    {
        nint found = 0;
        Win.EnumWindows((h, _) => {
            if (Win.Pid(h) != chrome.Id || Win.Class(h) != "Chrome_WidgetWin_1" || Win.Title(h).Length == 0) return true;
            found = h; return false;
        }, 0);
        return found;
    }
    public void OpenPrivateWindow()
    {
        var context = Call(browserEndpoint!, "Target.createBrowserContext", new {}).GetAwaiter().GetResult().GetProperty("browserContextId").GetString();
        var target = Call(browserEndpoint!, "Target.createTarget", new { browserContextId = context, newWindow = true, url = "about:blank" }).GetAwaiter().GetResult();
        Eval(target.GetProperty("targetId").GetString()!, "document.title='FocusLock private fixture';true");
    }
    public nint PrivateWindow()
    {
        nint found = 0;
        Win.EnumWindows((h, _) => {
            if (Win.Pid(h) != chrome.Id || Win.Class(h) != "Chrome_WidgetWin_1" || !Win.Title(h).Contains("FocusLock private fixture")) return true;
            found = h; return false;
        }, 0);
        return found;
    }
    public static void CheckWaitingHost(string host, string profile)
    {
        var launch = new ProcessStartInfo(host) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true };
        launch.ArgumentList.Add(ChromeNative.Origin); launch.ArgumentList.Add("--parent-window=0");
        launch.Environment["LOCALAPPDATA"] = profile;
        using var process = Process.Start(launch)!;
        try
        {
            ChromeNative.Write(process.StandardInput.BaseStream, new { type = "hello", protocol = 1 }).GetAwaiter().GetResult();
            ChromeNative.Write(process.StandardInput.BaseStream, new { type = "foreground" }).GetAwaiter().GetResult();
            var idle = ChromeNative.Read(process.StandardOutput.BaseStream).WaitAsync(TimeSpan.FromSeconds(6)).GetAwaiter().GetResult();
            if (idle?.GetProperty("mode").GetString() != "idle") throw new Exception("Idle host failed to release Chrome.");
            process.StandardInput.Close();
            if (!process.WaitForExit(6000) || process.ExitCode != 0) throw new Exception("Native host outlived Chrome.");
        }
        finally { if (!process.HasExited) { process.Kill(); process.WaitForExit(5000); } }
    }
    public void Dispose()
    {
        try { if (!chrome.HasExited) { chrome.Kill(entireProcessTree:true); chrome.WaitForExit(5000); } }
        finally { chrome.Dispose(); http.Dispose(); RestoreRegistration(); }
    }
}
