using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace Pulse;

// Only this on-demand child owns the socket, the compression context and the
// browser session. The resident HUD never opens a network listener.
static partial class Studio
{
    static string Token() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    static string key = "", launch = "", origin = "", host = "";
    static long expires;
    static volatile bool done;
    // One connection per document. Reconnecting or changing the time scale
    // replaces that document's reader only. Reserve HTTP/1.1 connections
    // for settings, reload and detach even when several windows are open.
    const int MaxStreams = 4;
    sealed class PageStream(string id, long opened)
    {
        public readonly string Id = id;
        public readonly long Opened = opened;
        public long Visibility = opened;
        public volatile bool Dormant, Retired;
    }
    static readonly Dictionary<string, PageStream> pages = new(StringComparer.Ordinal);
    static StreamWriter outbound;
    static StreamReader inbound;
    static readonly object send = new();
    static readonly Dictionary<string, (string Type, byte[] Bytes)> assets = new();
    const string Headers =
        "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\n" +
        "Cross-Origin-Resource-Policy: same-origin\r\nX-Frame-Options: DENY\r\n" +
        "Content-Security-Policy: default-src 'none'; script-src 'self'; connect-src 'self'; " +
        "style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; frame-ancestors 'none'; " +
        "base-uri 'none'; form-action 'none'\r\n";

    static void KeepAlive(int ms = 90000) => Interlocked.Exchange(ref expires, Environment.TickCount64 + ms);

    public static int Serve(string[] args)
    {
        bool test = args.Contains("--test");
        if (test) App.Data = Path.Combine(App.Root, "test-data");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            if (!Console.IsInputRedirected || !Console.IsOutputRedirected || args.Length < 2
                || !int.TryParse(args[1], out var parentId)) return 1;
            if (!test)
            {
                using var identity = WindowsIdentity.GetCurrent();
                if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                    throw new InvalidOperationException("控制台需要以普通用户身份启动");
            }
            using var parent = Process.GetProcessById(parentId);
            outbound = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
            inbound = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
            foreach (var file in new[] { "index.html", "studio.css", "studio.js", "charts.js", "workshop.js", "review.js", "controls.js", "measure.js", "view.js", "research.js", "pairs.js" })
            {
                using var src = typeof(Studio).Assembly.GetManifestResourceStream("Pulse.web." + file);
                using var bytes = new MemoryStream();
                src.CopyTo(bytes);
                assets[file == "index.html" ? "/" : "/" + file] =
                    (file.EndsWith("css") ? "text/css" : file.EndsWith("js") ? "text/javascript" : "text/html", bytes.ToArray());
            }
            listener.Start(12);
            host = "127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
            origin = "http://" + host;
            launch = Token();
            var url = origin + "/#" + launch;
            if (test) File.WriteAllText(Path.Combine(App.Data, "test-url"), url);
            else
            {
                string edge = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application\msedge.exe");
                if (File.Exists(edge))
                    Process.Start(new ProcessStartInfo(edge, "--app=" + url + " --window-size=1280,880") { UseShellExecute = false })?.Dispose();
                else Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
            }
            KeepAlive(60000);
            var slots = new SemaphoreSlim(12);
            while (!parent.HasExited && !done && Environment.TickCount64 < Interlocked.Read(ref expires))
            {
                if (!listener.Server.Poll(125000, SelectMode.SelectRead)) continue;
                var client = listener.AcceptTcpClient();
                if (!slots.Wait(0)) { client.Dispose(); continue; }
                _ = Task.Run(async () =>
                {
                    try { await HandleAsync(client); }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException) { }
                    catch (Exception e) { if (!done) App.Error("控制台会话", e); }
                    finally { client.Dispose(); slots.Release(); }
                });
            }
            return 0;
        }
        catch (Exception e) { App.Error("控制台启动", e); return 1; }
        finally
        {
            done = true;
            listener.Stop();
            if (test) try { File.Delete(Path.Combine(App.Data, "test-url")); } catch { }
        }
    }

    static string AskParent(string line)
    {
        // Serialize only the request/response pair, never a socket write,
        // historical file scan, wait for the next tick or browser rendering.
        lock (send)
        {
            outbound.WriteLine(line);
            var result = inbound.ReadLine();
            if (result == null) { done = true; throw new EndOfStreamException(); }
            return result;
        }
    }

    static async Task Respond(NetworkStream stream, int status, string type, byte[] body, bool keep)
    {
        var hdr = "HTTP/1.1 " + status + (status == 200 ? " OK" : " Error") + "\r\n" + Headers +
            "Connection: " + (keep ? "keep-alive" : "close") + "\r\nContent-Type: " + type +
            "; charset=utf-8\r\nContent-Length: " + body.Length + "\r\n\r\n";
        using var timeout = new CancellationTokenSource(3500);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(hdr), timeout.Token);
        if (body.Length > 0) await stream.WriteAsync(body, timeout.Token);
    }

    static async Task HandleAsync(TcpClient client)
    {
        client.NoDelay = true;
        using var stream = client.GetStream();
        var header = new byte[8192];
        for (int requests = 0; requests < 100 && !done; requests++)
        {
            using var timeout = new CancellationTokenSource(6500);
            int used = 0, split = -1;
            while (used < header.Length)
            {
                int r = await stream.ReadAsync(header.AsMemory(used), timeout.Token);
                if (r <= 0) return;
                int start = Math.Max(0, used - 3);
                used += r;
                int end = header.AsSpan(start, used - start).IndexOf("\r\n\r\n"u8);
                if (end >= 0) { split = start + end; break; }
            }
            if (split < 0) break;
            var lines = Encoding.ASCII.GetString(header, 0, split).Split("\r\n");
            var parts = lines[0].Split(' ');
            if (parts.Length != 3 || parts[2] != "HTTP/1.1") break;
            var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            bool valid = true;
            foreach (var row in lines.Skip(1))
            {
                int i = row.IndexOf(':');
                if (i < 1 || !h.TryAdd(row[..i].Trim(), row[(i + 1)..].Trim())) { valid = false; break; }
            }
            if (!valid || h.GetValueOrDefault("Host") != host || h.ContainsKey("Transfer-Encoding")) break;
            int initial = used - split - 4;
            bool keep = requests < 99 && !string.Equals(h.GetValueOrDefault("Connection"), "close", StringComparison.OrdinalIgnoreCase);
            if (parts[0] == "GET" && assets.TryGetValue(parts[1], out var asset))
            {
                if (initial != 0 || h.GetValueOrDefault("Content-Length", "0") != "0") break;
                await Respond(stream, 200, asset.Type, asset.Bytes, keep);
                if (!keep) return;
                continue;
            }
            bool streaming = parts[1] == "/api/stream";
            if (parts[0] != "POST" || !streaming && parts[1] != "/api" || h.GetValueOrDefault("Origin") != origin ||
                !int.TryParse(h.GetValueOrDefault("Content-Length"), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ||
                n < 1 || n > 65536 || initial > n) break;
            byte[] body = new byte[n];
            header.AsSpan(split + 4, initial).CopyTo(body);
            await stream.ReadExactlyAsync(body.AsMemory(initial), timeout.Token);
            string line = Encoding.UTF8.GetString(body);
            if (line.Contains('\n') || line.Contains('\r') || line.Contains('\0')) break;
            string answer = null;
            PageStream channel = null;
            long cursor = 0, record = 0;
            string scale = null;
            lock (send)
            {
                if (!streaming && launch.Length != 0 && line == "hello " + launch)
                {
                    launch = "";
                    key = Token();
                    answer = "{\"key\":\"" + key + "\"}";
                }
                else
                {
                    if (key.Length == 0 || !line.StartsWith(key + " ", StringComparison.Ordinal)) break;
                    line = line[(key.Length + 1)..];
                    if (streaming)
                    {
                        string[] p = line.Split(' ');
                        if (p.Length != 6 || p[0] != "stream" || p[1] is not ("fast" or "slow")
                            || !long.TryParse(p[2], out cursor) || cursor < 0 || !long.TryParse(p[3], out record)
                            || p[4].Length is < 8 or > 48 || !p[4].All(char.IsAsciiLetterOrDigit)
                            || !long.TryParse(p[5], out long opened) || opened <= 0) break;
                        scale = p[1];
                        if (pages.TryGetValue(p[4], out var prior))
                        {
                            if (prior.Opened >= opened) break;
                            prior.Retired = true;
                        }
                        if (prior != null || pages.Count < MaxStreams)
                        {
                            pages[p[4]] = channel = new PageStream(p[4], opened);
                            if (prior != null && prior.Visibility > opened)
                            {
                                channel.Visibility = prior.Visibility;
                                channel.Dormant = prior.Dormant;
                            }
                        }
                    }
                    else if (line == "close") { done = true; answer = "{}"; }
                    else if (line.StartsWith("detach ", StringComparison.Ordinal))
                    {
                        if (pages.Remove(line[7..], out var detached))
                        {
                            detached.Retired = true;
                            if (pages.Count == 0) KeepAlive(3000); // Allow reload.
                        }
                        answer = "{}";
                    }
                    else if (line.StartsWith("hide ", StringComparison.Ordinal) || line.StartsWith("wake ", StringComparison.Ordinal))
                    {
                        // Visibility changes can arrive out of order on different
                        // HTTP connections. Never let an old hide undo a wake.
                        string[] p = line.Split(' ');
                        if (p.Length != 3 || !long.TryParse(p[2], out long revision)) break;
                        if (pages.TryGetValue(p[1], out var target) && revision > target.Visibility)
                        {
                            target.Visibility = revision;
                            target.Dormant = line[0] == 'h';
                        }
                        answer = "{}";
                    }
                }
                // A late visibility event after detach must not extend the reload grace period.
                if (!line.StartsWith("detach ", StringComparison.Ordinal) && (pages.Count > 0 || line is "init" || launch.Length > 0))
                    KeepAlive();
            }
            if (streaming)
            {
                if (channel == null)
                {
                    await Respond(stream, 429, "text/plain", [], false);
                    return;
                }
                bool gzip = h.GetValueOrDefault("Accept-Encoding", "").Contains("gzip", StringComparison.OrdinalIgnoreCase);
                await StreamAsync(stream, channel, scale, cursor, record, gzip);
                return;
            }
            if (answer == null)
            {
                answer = AskParent(line);
                if (line == "lastgame") answer = GameHistory.Fallback(answer);
                if (line.StartsWith("replay ", StringComparison.Ordinal) && long.TryParse(answer, out long stamp) && stamp > 0)
                    answer = Archive.Replay(stamp);
            }
            await Respond(stream, 200, "application/json", Encoding.UTF8.GetBytes(answer), keep && !done);
            if (!keep || done) return;
        }
        await Respond(stream, 403, "text/plain", [], false);
    }

    // The session key never enters the URL, the SSE data or diagnostic logs.
    // Tick payloads include only changed fields, new rows and event revisions.
    static async Task StreamAsync(NetworkStream stream, PageStream channel, string scale, long cursor, long record, bool gzip)
    {
        try
        {
            string hdr = "HTTP/1.1 200 OK\r\n" + Headers +
                "Content-Type: text/event-stream; charset=utf-8\r\nConnection: keep-alive\r\nTransfer-Encoding: chunked\r\n" +
                (gzip ? "Content-Encoding: gzip\r\n" : "") + "\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(hdr));
            using var wire = new MemoryStream(2048);
            using var compressed = gzip ? new GZipStream(wire, CompressionLevel.Fastest, true) : null;
            using var delta = new Changes();
            Stream data = compressed ?? (Stream)wire;
            while (!done && !channel.Retired)
            {
                long next = Environment.TickCount64 + 1000;
                wire.SetLength(0);
                if (channel.Dormant) data.Write(": idle\n\n"u8);
                else
                {
                    string nextSample = AskParent($"tail {scale} {cursor} {record}");
                    data.Write("data: "u8);
                    delta.Write(data, nextSample, ref cursor, ref record);
                    data.Write("\n\n"u8);
                }
                data.Flush();
                int n = checked((int)wire.Length);
                using (var timeout = new CancellationTokenSource(3000))
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(n.ToString("X") + "\r\n"), timeout.Token);
                    await stream.WriteAsync(wire.GetBuffer().AsMemory(0, n), timeout.Token);
                    await stream.WriteAsync("\r\n"u8.ToArray(), timeout.Token);
                }
                lock (send)
                {
                    if (channel.Retired) break;
                    KeepAlive();
                }
                await Task.Delay((int)Math.Clamp(next - Environment.TickCount64, 100, 1000));
            }
        }
        finally
        {
            lock (send)
            {
                if (!channel.Retired && pages.Remove(channel.Id) && !done && pages.Count == 0) KeepAlive(3000);
            }
        }
    }

    sealed class Changes : IDisposable
    {
        JsonDocument previous;
        public void Dispose() => previous?.Dispose();

        static bool Equal(JsonElement a, JsonElement b) => a.ValueKind == b.ValueKind && a.ValueKind switch
        {
            JsonValueKind.String => a.ValueEquals(b.GetString()),
            JsonValueKind.Number => a.GetDouble() == b.GetDouble(),
            JsonValueKind.Array or JsonValueKind.Object => a.GetRawText() == b.GetRawText(),
            _ => true
        };

        public void Write(Stream target, string json, ref long cursor, ref long record)
        {
            var current = JsonDocument.Parse(json);
            try
            {
                using var w = new Utf8JsonWriter(target);
                w.WriteStartObject();
                foreach (var item in current.RootElement.EnumerateObject())
                {
                    if (item.NameEquals("cursor")) cursor = item.Value.GetInt64();
                    if (item.NameEquals("eventId")) record = item.Value.GetInt64();
                    if (previous != null && (item.NameEquals("sample") || item.NameEquals("aether"))
                        && previous.RootElement.TryGetProperty(item.Name, out var old))
                    {
                        w.WriteStartObject(item.Name);
                        var prior = old.EnumerateObject();
                        foreach (var field in item.Value.EnumerateObject())
                        {
                            if (!prior.MoveNext() || !field.NameEquals(prior.Current.Name) || !Equal(field.Value, prior.Current.Value))
                                field.WriteTo(w);
                        }
                        w.WriteEndObject();
                    }
                    else item.WriteTo(w);
                }
                w.WriteEndObject();
                previous?.Dispose();
                previous = current;
            }
            catch { current.Dispose(); throw; }
        }
    }
}
