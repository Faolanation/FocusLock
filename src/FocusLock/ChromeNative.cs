using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace FocusLock;

internal static class ChromeNative
{
    internal const string ExtensionId = "mppmamnecnechibogplfipllemipaejl";
    internal const string Origin = "chrome-extension://" + ExtensionId + "/";
    internal const string Host = "com.focuslock.chrome";
    private const string ProofKey = "FocusLock.Chrome.Window";
    internal static string PipeName(string dataRoot)
    {
        string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot)).ToUpperInvariant();
        string scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..24];
        return "FocusLock.Chrome." + System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value + "." + scope;
    }
    internal static string DirectoryFor(Store store) => Path.Combine(store.Root, "Chrome扩展");

    internal static void Install(Store store, string executable)
    {
        string dir = DirectoryFor(store);
        Directory.CreateDirectory(dir);
        var assembly = typeof(ChromeNative).Assembly;
        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith("ChromeFiles.", StringComparison.Ordinal)))
        {
            string file = Path.Combine(dir, resource["ChromeFiles.".Length..]);
            using var input = assembly.GetManifestResourceStream(resource)!;
            using var bytes = new MemoryStream(); input.CopyTo(bytes);
            byte[] content = bytes.ToArray();
            if (File.Exists(file) && File.ReadAllBytes(file).AsSpan().SequenceEqual(content)) continue;
            string staging = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.WriteAllBytes(staging, content); File.Move(staging, file, true); }
            finally { File.Delete(staging); }
        }
        string manifest = Path.Combine(store.Root, "chrome-native.json");
        Store.Write(manifest, new { name = Host, description = "FocusLock for Google Chrome", path = Path.GetFullPath(executable),
            type = "stdio", allowed_origins = new[] { Origin } });
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Google\Chrome\NativeMessagingHosts\" + Host);
        key.SetValue("", manifest);
    }

    internal static void OpenChrome(string? url = null)
    {
        var roots = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.LocalApplicationData };
        var executable = roots.Select(r => Path.Combine(Environment.GetFolderPath(r), @"Google\Chrome\Application\chrome.exe")).FirstOrDefault(File.Exists);
        var info = new ProcessStartInfo(executable ?? "chrome.exe") { UseShellExecute = true };
        if (url != null) info.ArgumentList.Add(url);
        Process.Start(info)?.Dispose();
    }

    internal static async Task<JsonElement?> Read(Stream source, CancellationToken ct = default)
    {
        byte[] header = new byte[4];
        if (await source.ReadAsync(header.AsMemory(0, 1), ct).ConfigureAwait(false) == 0) return null;
        await source.ReadExactlyAsync(header.AsMemory(1), ct).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 2 or > 1048576) throw new InvalidDataException("Chrome 消息长度无效。");
        byte[] data = new byte[length];
        await source.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<JsonElement>(data);
    }

    internal static async Task Write(Stream destination, object value, CancellationToken ct = default)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(value);
        byte[] frame = new byte[data.Length + 4];
        BinaryPrimitives.WriteInt32LittleEndian(frame, data.Length);
        data.CopyTo(frame.AsSpan(4));
        await destination.WriteAsync(frame, ct).ConfigureAwait(false);
        await destination.FlushAsync(ct).ConfigureAwait(false);
    }

    private static bool IsChrome(nint hwnd) => hwnd != 0 && Win.Class(hwnd) == "Chrome_WidgetWin_1" &&
        Path.GetFileName(Win.Image(Win.Pid(hwnd))).Equals("chrome.exe", StringComparison.OrdinalIgnoreCase);
    internal static bool Approve(nint hwnd, int proof, Guid session) => proof > 0 && IsChrome(hwnd) &&
        Win.GetProp(hwnd, ProofKey) == proof && Win.SetProp(hwnd, ApprovalKey(session), proof);
    internal static string ApprovalKey(Guid id) => "FocusLock.Chrome." + id.ToString("N");
    internal static bool Approved(nint hwnd, Guid id)
    {
        bool HasProof(nint h)
        {
            var value = Win.GetProp(h, ApprovalKey(id));
            return value != 0 && value == Win.GetProp(h, ProofKey);
        }
        if (HasProof(hwnd)) return true;
        // Chrome's native dropdowns and common file dialogs belong to the verified browser window.
        // Independent profile windows and document popups require their own proof.
        if (Win.Class(hwnd) is not ("Chrome_WidgetWin_2" or "#32768" or "#32770" or "tooltips_class32")) return false;
        uint pid = Win.Pid(hwnd);
        for (nint owner = Win.GetWindow(hwnd, 4); owner != 0 && Win.Pid(owner) == pid; owner = Win.GetWindow(owner, 4))
            if (HasProof(owner)) return true;
        return false;
    }

    internal static async Task<int> Run(string[] args)
    {
        try
        {
            using var input = Console.OpenStandardInput(); using var output = Console.OpenStandardOutput();
            var first = await Read(input);
            if (first == null || !first.Value.TryGetProperty("type", out var type)) return 1;
            if (type.GetString() == "identify")
            {
                const string prefix = "--parent-window=";
                var arg = args.FirstOrDefault(s => s.StartsWith(prefix, StringComparison.Ordinal));
                nint hwnd = arg != null && long.TryParse(arg[prefix.Length..], out var h) ? Win.GetAncestor((nint)h, 2) : 0;
                int proof = RandomNumberGenerator.GetInt32(1, int.MaxValue);
                if (!IsChrome(hwnd) || !Win.SetProp(hwnd, ProofKey, proof)) { hwnd = 0; proof = 0; }
                await Write(output, new { handle = (long)hwnd, proof });
                return 0;
            }
            if (type.GetString() != "hello") return 1;
            using var pipe = new NamedPipeClientStream(".", PipeName(Store.ForUser().Root), PipeDirection.InOut, PipeOptions.Asynchronous);
            // Hold this native port while Chrome is open, including when the desktop app is closed.
            // Its first read also notices a closed browser without waiting for the desktop app to run.
            var fromBrowser = Task.Run(() => Read(input));
            bool sentIdle = false;
            while (!pipe.IsConnected)
            {
                // Drain idle focus-change messages and keep observing EOF if Chrome exits before the app starts.
                while (fromBrowser.IsCompleted)
                {
                    if (await fromBrowser == null) return 0;
                    fromBrowser = Task.Run(() => Read(input));
                }
                try { await pipe.ConnectAsync(1800); }
                catch (TimeoutException)
                {
                    if (!sentIdle) { await Write(output, new { type = "state", mode = "idle", revision = "", sites = Array.Empty<object>() }); sentIdle = true; }
                }
            }
            await Write(pipe, first.Value);
            var upstream = Task.Run(async () =>
            {
                var message = await fromBrowser;
                while (message is {} frame) { await Write(pipe, frame); message = await Read(input); }
            });
            var downstream = Task.Run(async () =>
            {
                while (await Read(pipe) is {} frame) await Write(output, frame);
            });
            await await Task.WhenAny(upstream, downstream);
            return 0;
        }
        catch (Exception) { return 1; } // Native hosts must never print diagnostics to Chrome's framed stdout.
    }
}
