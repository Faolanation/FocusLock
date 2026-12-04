using System.IO;
using System.IO.Pipes;

namespace FocusLock.Checks;

internal static partial class Checks
{
    private static int StreamingSuite(string executable)
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FocusLock-checks-" + Guid.NewGuid().ToString("N"))).FullName;
        Environment.SetEnvironmentVariable(RootKey, root);
        Console.WriteLine(root);
        try
        {
            var local = Path.Combine(root, "stream-user");
            using var fixture = new TestSite("chatgpt.com", "auth.openai.com", "challenges.cloudflare.com", "ws.chatgpt.com");
            using var pipe = new NamedPipeServerStream(ChromeNative.PipeName(Path.Combine(local, "FocusLock")), PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var chrome = new ChromeFixture(root, executable, local, fixture.ChromeFlags, headless: true);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            pipe.WaitForConnectionAsync(timeout.Token).GetAwaiter().GetResult();
            var hello = ChromeNative.Read(pipe, timeout.Token).GetAwaiter().GetResult();
            Expect(hello?.GetProperty("type").GetString() == "hello", "the packaged extension connects to the isolated focus session");
            var site = new { host = "chatgpt.com", scheme = "", port = -1, subdomains = false, page = (string?)null, startUrl = "https://chatgpt.com/", label = "chatgpt.com" };
            ChromeNative.Write(pipe, new {type = "state", mode = "focus", revision = "stream-test", sites = new[] {site}}, timeout.Token).GetAwaiter().GetResult();
            Until(chrome.Listening, "isolated Chrome for Testing starts");
            string? worker = null;
            Until(() => (worker = chrome.Target(ChromeNative.Origin + "worker.js")) != null &&
                chrome.Eval(worker, "chrome.declarativeNetRequest.getSessionRules().then(r=>r.length>1)").GetBoolean(),
                "the real worker installed the focus rules");
            StreamingReply(chrome, worker!, fixture);
            Console.WriteLine(File.ReadAllText(Log));
            return 0;
        }
        catch (Exception e)
        {
            if (File.Exists(Log)) Console.WriteLine(File.ReadAllText(Log));
            Console.WriteLine(e);
            return 1;
        }
    }

    // Chrome maps these HTTPS names and the WSS endpoint to our pinned loopback fixture.
    private static void StreamingReply(ChromeFixture chrome, string worker, TestSite fixture)
    {
        string origin = fixture.Root;
        string tab = chrome.NewTab(origin + "/");
        try
        {
            Until(() => chrome.Eval(tab, "!!document.querySelector('#ready')").GetBoolean(),
                "the whitelisted chat fixture opens during focus");
        }
        catch (TimeoutException e)
        {
            throw new Exception($"Loopback TLS accepted {fixture.Accepted} connections, handled {fixture.HttpRequests} requests. {fixture.LastError}", e);
        }
        chrome.Eval(tab, """
            window.reply = {events: [], updates: [], times: [], verified: false, eof: false, closed: false};
            window.addEventListener('message', e => {
              if (e.origin === 'https://auth.openai.com' && e.data === 'verified') reply.verified = true;
            });
            const socket = new WebSocket('wss://ws.chatgpt.com/updates');
            socket.onmessage = e => reply.updates.push(Number(e.data));
            socket.onclose = e => { reply.closed = e.code === 1000; };
            (async () => {
              const response = await fetch('/events', {method: 'POST'});
              const reader = response.body.pipeThrough(new TextDecoderStream()).getReader();
              let buffer = '';
              while (true) {
                const {done,value} = await reader.read();
                if (done) { reply.eof = true; break; }
                buffer += value;
                let end;
                while ((end = buffer.indexOf('\n\n')) >= 0) {
                  reply.events.push(Number(buffer.slice(6, end)));
                  reply.times.push(performance.now());
                  buffer = buffer.slice(end + 2);
                  if (reply.events.length === 2) {
                    history.replaceState({}, '', '/c/stream-check');
                    const frame = document.createElement('iframe');
                    frame.src = 'https://auth.openai.com/verify';
                    document.body.append(frame);
                  }
                }
              }
            })();
            true
            """);
        Until(() => chrome.Eval(tab, "reply.eof && reply.closed").GetBoolean(),
            "the HTTP response and WebSocket updates reach their normal end during focus", 10500);
        Expect(chrome.Eval(tab, """
            reply.events.join() === '1,2,3,4,5,6' && reply.updates.join() === '1,2,3,4,5,6' &&
            reply.times[5] - reply.times[0] >= 1200
            """).GetBoolean(), "all six delayed response chunks and six socket updates arrive in order");
        Expect(chrome.Target(origin + "/c/stream-check") == tab && chrome.Eval(worker,
            "chrome.tabs.query({active:true,lastFocusedWindow:true}).then(t=>t[0]?.url)").GetString() == origin + "/c/stream-check",
            "the original chat stays open and selected through its conversation URL change");
        Until(() => chrome.Eval(tab, "reply.verified").GetBoolean(),
            "nested cross-origin verification completes inside the whitelisted chat");
        Expect(chrome.Eval(worker, """
            (async () => {
              const dnr = chrome.declarativeNetRequest;
              const rules = await dnr.getSessionRules();
              async function blocked(url, type, initiator, topUrl) {
                const {matchedRules} = await dnr.testMatchOutcome({url, type, initiator, topUrl});
                return matchedRules.some(match => rules.find(r => r.id === match.ruleId)?.action.type === 'block');
              }
              const chat = 'https://chatgpt.com';
              const auth = 'https://auth.openai.com/verify';
              const other = 'https://example.org';
              return await blocked(auth, 'main_frame', chat, chat) &&
                await blocked(auth, 'sub_frame', chat, other) &&
                await blocked(auth, 'sub_frame', other, chat) &&
                await blocked('https://auth.openai.com.example.org/', 'sub_frame', chat, chat) &&
                await blocked('http://auth.openai.com/', 'sub_frame', chat, chat) &&
                await blocked('https://www.youtube.com/embed/video', 'sub_frame', chat, chat);
            })()
            """).GetBoolean(), "verification hosts stay blocked as destinations, from unrelated sites and for unrelated embedded content");
    }
}
