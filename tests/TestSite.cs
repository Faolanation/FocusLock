using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace FocusLock.Checks;

internal sealed class TestSite : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2? certificate;
    public string[] ChromeFlags { get; } = [];
    public string Root { get; }
    public string RedirectTo { get; set; } = "";
    public int Visits;
    public int Accepted;
    public int HttpRequests;
    public string? LastError;
    public TestSite(params string[] httpsNames)
    {
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Root = "http://127.0.0.1:" + port;
        if (httpsNames.Length > 0)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=FocusLock loopback test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            foreach (var host in httpsNames) names.AddDnsName(host);
            request.CertificateExtensions.Add(names.Build());
            using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
            // Schannel server credentials require a loadable private key container.
            certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null);
            string pin = Convert.ToBase64String(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));
            ChromeFlags = ["--ignore-certificate-errors-spki-list=" + pin,
                "--host-resolver-rules=" + string.Join(", ", httpsNames.Select(host => $"MAP {host} 127.0.0.1:{port}"))];
            Root = "https://" + httpsNames[0];
        }
        _ = Serve();
    }
    private async Task Serve()
    {
        while (true)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(); } catch { return; }
            Interlocked.Increment(ref Accepted);
            _ = Reply(client);
        }
    }
    private async Task Reply(TcpClient client)
    {
        using (client)
        {
            try
            {
                using Stream stream = certificate == null ? client.GetStream() : new SslStream(client.GetStream());
                if (stream is SslStream tls) await tls.AuthenticateAsServerAsync(certificate!);
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
                var line = await reader.ReadLineAsync() ?? "";
                if (!line.StartsWith("GET ", StringComparison.Ordinal) && !line.StartsWith("POST /events ", StringComparison.Ordinal)) return;
                Interlocked.Increment(ref HttpRequests);
                string? socketKey = null;
                while (await reader.ReadLineAsync() is { Length: > 0 } headerLine)
                    if (headerLine.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                        socketKey = headerLine["Sec-WebSocket-Key:".Length..].Trim();
                string route = line.Split(' ').ElementAtOrDefault(1) ?? "/";
                string body = "<!doctype html><meta charset=utf-8><title>FocusLock fixture</title><p id='ready'>Study page</p><script>if(parent!==self)parent.postMessage('frame-rendered','*')</script>";
                if (route != "/favicon.ico") Interlocked.Increment(ref Visits);
                if (route == "/events") { await StreamEvents(stream); return; }
                if (route == "/updates" && socketKey != null) { await StreamSocket(stream, socketKey); return; }
                if (route == "/verify") body = """
                    <script>onmessage = e => { if(e.origin === 'https://challenges.cloudflare.com' && e.data === 'verified')
                      parent.postMessage('verified', 'https://chatgpt.com'); };</script>
                    <iframe src="https://challenges.cloudflare.com/check"></iframe>
                    """;
                if (route == "/check") body = "<script>parent.postMessage('verified','https://auth.openai.com')</script>";
                string header = route == "/redirect" ? "HTTP/1.1 302 Found\r\nLocation: " + RedirectTo + "\r\n" : "HTTP/1.1 200 OK\r\n";
                byte[] bytes = Encoding.UTF8.GetBytes(body);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(header + $"Content-Type: text/html; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"));
                await stream.WriteAsync(bytes);
            }
            catch (Exception e) when (e is IOException or AuthenticationException or WebSocketException)
            { LastError = e.GetBaseException().Message; }
        }
    }
    private static async Task StreamEvents(Stream stream)
    {
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n"u8.ToArray());
        for (int i = 1; i <= 6; ++i)
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes($"data: {i}\n\n"));
            await stream.FlushAsync();
            if (i < 6) await Task.Delay(450);
        }
    }

    private static async Task StreamSocket(Stream stream, string key)
    {
        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n"));
        using var socket = WebSocket.CreateFromStream(stream, true, null, Timeout.InfiniteTimeSpan);
        for (int i = 1; i <= 6; ++i)
        {
            await socket.SendAsync(Encoding.ASCII.GetBytes(i.ToString()), WebSocketMessageType.Text, true, CancellationToken.None);
            if (i < 6) await Task.Delay(450);
        }
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
    }
    public void Dispose() { listener.Stop(); certificate?.Dispose(); }
}
