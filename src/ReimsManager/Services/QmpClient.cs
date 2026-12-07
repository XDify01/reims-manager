using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ReimsManager.Services;

internal static partial class QmpClient
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(string lpszLongPath, StringBuilder lpszShortPath, uint cchBuffer);

    internal static string GetUnixSocketPath(string vmDirectory)
    {
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(vmDirectory).TrimEnd('\\', '/').ToLowerInvariant()));
        string id = Convert.ToHexStringLower(digest.AsSpan(0, 8));
        string tmp = Path.GetTempPath();
        var sb = new StringBuilder(260);
        uint n = GetShortPathNameW(tmp, sb, (uint)sb.Capacity);
        string dir = (n > 0 && n < sb.Capacity) ? sb.ToString() : tmp;
        string candidate = Path.Combine(dir, $"reims-qmp-{id}.sock");
        if (Encoding.UTF8.GetByteCount(candidate) > 95 || candidate.Any(c => c > 0x7F)) {
            string altDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Reims", "run");
            Directory.CreateDirectory(altDir);
            candidate = Path.Combine(altDir, $"r-{id}.sock");
        }
        return candidate;
    }

    internal static async Task<JsonDocument> ExecuteUnixAsync(string socketPath, string command, object? arguments = null, CancellationToken cancellation = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await sock.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), token).ConfigureAwait(false);
        using var stream = new NetworkStream(sock, ownsSocket: false);
        return await ExecuteOnStreamAsync(stream, command, arguments, token).ConfigureAwait(false);
    }

    internal static async Task<string?> WaitForResetOrShutdownEventUnixAsync(string socketPath, CancellationToken cancellation)
    {
        using var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await sock.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellation).ConfigureAwait(false);
        using var stream = new NetworkStream(sock, ownsSocket: false);
        using var reader = new StreamReader(stream, Encoding.UTF8, false, 1024, true);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, true) { AutoFlush = true, NewLine = "\n" };
        using (var greeting = JsonDocument.Parse(await ReadLineAsync(reader, cancellation).ConfigureAwait(false))) {
            if (!greeting.RootElement.TryGetProperty("QMP", out _)) return null;
        }
        string capId = Guid.NewGuid().ToString("N");
        await writer.WriteLineAsync(JsonSerializer.Serialize(new { execute = "qmp_capabilities", id = capId }).AsMemory(), cancellation).ConfigureAwait(false);
        while (!cancellation.IsCancellationRequested) {
            string line = await ReadLineAsync(reader, cancellation).ConfigureAwait(false);
            using var msg = JsonDocument.Parse(line);
            var root = msg.RootElement;
            if (root.TryGetProperty("event", out var evProp)) {
                string? ev = evProp.GetString();
                if (ev == "RESET") return "reset";
                if (ev == "SHUTDOWN") {
                    bool guest = root.TryGetProperty("data", out var data) &&
                                 data.TryGetProperty("guest", out var g) && g.ValueKind == JsonValueKind.True;
                    string? reason = root.TryGetProperty("data", out var d2) &&
                                     d2.TryGetProperty("reason", out var r) ? r.GetString() : null;
                    if ((guest && reason == "guest-reset") || reason == "host-qmp-system-reset") return "reset";
                    return reason ?? "shutdown";
                }
            }
        }
        return null;
    }
    internal static Task<string> QueryStatusAsync(int port, CancellationToken cancellation = default) =>
        ExecuteAsync(port, "query-status", null, cancellation).ContinueWith(t => {
            using var doc = t.GetAwaiter().GetResult();
            return doc.RootElement.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String
                ? status.GetString() ?? "unknown"
                : "unknown";
        }, TaskContinuationOptions.ExecuteSynchronously);

    internal static Task<JsonDocument> ExecuteAsync(int port, string command, object? arguments = null, CancellationToken cancellation = default) =>
        Task.Run(() => {
            if (port is < 1024 or > 65535) throw new InvalidDataException(UiText.T("VM の管理ポートが不正です。"));
            using var mutex = new Mutex(false, $"Local\\ReimsManager.Qmp.{port}");
            bool locked = false;
            try {
                try { locked = WaitHandle.WaitAny([mutex, cancellation.WaitHandle], TimeSpan.FromSeconds(5)) == 0; }
                catch (AbandonedMutexException) { locked = true; }
                cancellation.ThrowIfCancellationRequested();
                if (!locked) throw new IOException(UiText.T("VM の管理接続を使用中です。操作の完了後に再試行してください。"));
                // A named mutex must be released by its acquiring thread.
                return ExecuteCoreAsync(port, command, arguments, cancellation).GetAwaiter().GetResult();
            } finally {
                if (locked) mutex.ReleaseMutex();
            }
        }, cancellation);

    internal static async Task<string> HumanMonitorCommandAsync(int port, string commandLine, CancellationToken cancellation = default)
    {
        using var doc = await ExecuteAsync(port, "human-monitor-command", new Dictionary<string, object> { ["command-line"] = commandLine }, cancellation).ConfigureAwait(false);
        return doc.RootElement.ValueKind == JsonValueKind.String ? doc.RootElement.GetString() ?? "" : "";
    }

    internal static async Task<List<(string Name, string Type)>> QomListAsync(int port, string path, CancellationToken cancellation = default)
    {
        using var doc = await ExecuteAsync(port, "qom-list", new { path }, cancellation).ConfigureAwait(false);
        var list = new List<(string, string)>();
        if (doc.RootElement.ValueKind == JsonValueKind.Array) {
            foreach (var item in doc.RootElement.EnumerateArray()) {
                string name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                string type = item.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
                if (name.Length > 0) list.Add((name, type));
            }
        }
        return list;
    }

    internal static async Task<bool> QomGetBoolAsync(int port, string path, string property, CancellationToken cancellation = default)
    {
        using var doc = await ExecuteAsync(port, "qom-get", new { path, property }, cancellation).ConfigureAwait(false);
        if (doc.RootElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException(UiText.T("QEMU から不正なプロパティ値が返されました。"));
        return doc.RootElement.GetBoolean();
    }

    internal static async Task QomSetBoolAsync(int port, string path, string property, bool value, CancellationToken cancellation = default)
    {
        using var _ = await ExecuteAsync(port, "qom-set", new { path, property, value }, cancellation).ConfigureAwait(false);
    }

    private static async Task<JsonDocument> ExecuteCoreAsync(int port, string command, object? arguments, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        TimeSpan timeout = command is "device_add" or "device_del"
            ? TimeSpan.FromSeconds(15)
            : TimeSpan.FromSeconds(10);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, token).ConfigureAwait(false);
        using var stream = client.GetStream();
        return await ExecuteOnStreamAsync(stream, command, arguments, token).ConfigureAwait(false);
    }

    private static async Task<JsonDocument> ExecuteOnStreamAsync(Stream stream, string command, object? arguments, CancellationToken token)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, false, 1024, true);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, true) { AutoFlush = true, NewLine = "\n" };
        using (var greeting = JsonDocument.Parse(await ReadLineAsync(reader, token).ConfigureAwait(false))) {
            if (!greeting.RootElement.TryGetProperty("QMP", out _))
                throw new InvalidDataException(UiText.T("VM の管理接続を確認できませんでした。"));
        }

        JsonDocument? finalResult = null;
        var steps = new (string Cmd, object? Args)[] { ("qmp_capabilities", null), (command, arguments) };
        foreach (var (cmd, args) in steps) {
            string id = Guid.NewGuid().ToString("N");
            object payload = args is null
                ? new { execute = cmd, id }
                : new { execute = cmd, arguments = args, id };
            await writer.WriteLineAsync(JsonSerializer.Serialize(payload).AsMemory(), token).ConfigureAwait(false);
            while (true) {
                using var response = JsonDocument.Parse(await ReadLineAsync(reader, token).ConfigureAwait(false));
                var message = response.RootElement;
                if (!message.TryGetProperty("id", out var responseId) || responseId.ValueKind != JsonValueKind.String || responseId.GetString() != id)
                    continue;
                if (message.TryGetProperty("error", out var err)) {
                    string desc = err.TryGetProperty("desc", out var d) ? d.GetString() ?? "" : "";
                    throw new IOException(string.IsNullOrWhiteSpace(desc)
                        ? UiText.T("VM が管理コマンドを拒否しました。")
                        : UiText.Format($"VM が管理コマンドを拒否しました: {desc}"));
                }
                if (cmd == command) {
                    string raw = message.TryGetProperty("return", out var ret) ? ret.GetRawText() : "{}";
                    finalResult = JsonDocument.Parse(raw);
                }
                break;
            }
        }
        return finalResult ?? JsonDocument.Parse("{}");
    }

    private static async Task<string> ReadLineAsync(StreamReader reader, CancellationToken token)
    {
        var line = new StringBuilder();
        var character = new char[1];
        while (line.Length < 1024 * 1024) {
            if (await reader.ReadAsync(character.AsMemory(), token).ConfigureAwait(false) == 0)
                throw new EndOfStreamException(UiText.T("VM の管理接続が閉じられました。"));
            if (character[0] == '\n') return line.ToString();
            if (character[0] != '\r') line.Append(character[0]);
        }
        throw new InvalidDataException(UiText.T("VM の応答が上限を超えました。"));
    }
}
