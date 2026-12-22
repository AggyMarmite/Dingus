using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Dingus.Models;

namespace Dingus.Services;

/// <summary>
/// Self-tests (both apps) for things that go wrong slowly or rarely: the rewind buffer once it's full, a damaged settings
/// file, a refresh that only half arrives, a download that goes silent, recording HLS, a guide source that's down.
/// Never used outside the self-test.
/// </summary>
public static class ReviewChecks
{
    public static async Task RunAsync(Action<string> note, Action<Exception> error)
    {
        var dir = Path.Combine(Path.GetTempPath(), "dingus-selftest-review");
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        Directory.CreateDirectory(dir);
        async Task Check(string what, Func<Task<string>> run)
        {
            string wrong;
            try { wrong = await run(); } catch (Exception ex) { wrong = ex.ToString(); }
            note($"{what}: {wrong ?? "fine"}");
            if (wrong != null) error(new Exception(what + ": " + wrong));
        }
        try
        {
            await Check("rewind buffer once it's full", () => Task.Run(TimeshiftSession.SelfTest));
            await Check("damaged settings file", () => Task.Run(() => Settings(dir)));
            using var web = new Web();
            await Check("refresh with a part missing", () => Lists(web));
            await Check("download that goes silent", () => Silent(web));
            await Check("recording an HLS channel", () => Hls(web, dir));
            await Check("recording a channel that hangs up", () => HangsUp(web, dir));
            await Check("guide source that's down", () => Guides(web, dir));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    static string Settings(string dir)
    {
        var f = Path.Combine(dir, "settings.json");
        var s = new AppSettings { Volume = 41 };
        s.Playlists.Add(new PlaylistConfig { Name = "Mine" });
        SettingsStore.Write(f, s);
        s.Volume = 42;
        SettingsStore.Write(f, s);
        if (SettingsStore.Read(f) is not { Recovered: false, Settings.Volume: 42 }) return "a good file wasn't read as it was";
        File.WriteAllBytes(f, new byte[500]); // what a power cut can leave: the right size, nothing in it
        var (back, recovered) = SettingsStore.Read(f);
        if (!recovered || back.Volume != 41 || back.Playlists.Count != 1) return "the copy from the save before wasn't used";
        SettingsStore.Write(f, back);
        if (SettingsStore.Read(f) is not { Recovered: false, Settings.Volume: 41 }) return "it didn't save again afterwards";
        return File.Exists(f + ".damaged") ? null : "the damaged file wasn't put aside";
    }

    static async Task<string> Lists(Web web)
    {
        var x = new XtreamClient(web.Base, "u", "p");
        async Task<string> Try(string body, bool had, bool accept)
        {
            web.Films = body;
            try { return (await DataService.ListAsync(() => x.GetMoviesAsync(), had, accept)).Count.ToString(); }
            catch (Exception) { return "kept"; }
        }
        const string one = """{"stream_id":1,"name":"A Film"}""";
        foreach (var (body, had, accept, want) in new[]
                 {
                     ($"[{one}]", true, false, "1"), ("[]", true, false, "kept"), ("", true, false, "kept"), ("<html>Error</html>", true, false, "kept"),
                     ($"[{one},{{\"stream_id\":2,", true, false, "kept"), ($"[{one},{{\"stream_id\":2,", false, false, "kept"),
                     ("[]", true, true, "0"), ("", true, true, "kept"), ("[]", false, false, "0"), ("", false, false, "0"),
                 })
        {
            var got = await Try(body, had, accept);
            if (got != want) return $"“{body}” (some before: {had}, full refresh: {accept}) gave {got}, not {want}";
        }
        return null;
    }

    static async Task<string> Silent(Web web)
    {
        using var resp = await Http.Client.GetAsync(web.Base + "/silent", HttpCompletionOption.ResponseHeadersRead);
        await using var s = await Http.BodyAsync(resp, CancellationToken.None, TimeSpan.FromSeconds(2));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { while (await s.ReadAsync(new byte[100]) > 0) { } return "it ended as if everything had arrived"; }
        catch (IOException) { return sw.Elapsed < TimeSpan.FromSeconds(10) ? null : $"it took {sw.Elapsed.TotalSeconds:0} s"; }
    }

    static Recording Rec(string dir, string name, int seconds) => new()
    {
        Title = name, FilePath = Path.Combine(dir, name + ".ts"), Start = DateTime.Now, End = DateTime.Now.AddSeconds(seconds),
    };

    static async Task<string> Hls(Web web, string dir)
    {
        foreach (var address in new[] { "/live/list.m3u8", "/live/unlabelled" })
        {
            var r = Rec(dir, "hls" + address.Length, 9);
            web.StartHls();
            await RecordingService.RecordAsync(r, web.Base + address, CancellationToken.None);
            var b = File.ReadAllBytes(r.FilePath);
            if (b.Length == 0 || b.Length % 188 != 0) return $"{address}: {b.Length} bytes were saved";
            var pieces = new List<int>();
            for (int i = 0; i < b.Length; i += 188)
            {
                if (b[i] != 0x47) return $"{address}: what was saved isn't video";
                int n = b[i + 100];
                if (pieces.Count == 0 || pieces[^1] != n) pieces.Add(n);
            }
            if (pieces.Count < 5) return $"{address}: only {pieces.Count} pieces in 9 seconds";
            for (int i = 1; i < pieces.Count; i++) if (pieces[i] != pieces[i - 1] + 1) return $"{address}: pieces out of order or missing: {string.Join(",", pieces)}";
            if (b.Length != pieces.Count * Web.PiecePackets * 188) return $"{address}: part of a piece is missing or doubled";
        }
        return null;
    }

    static async Task<string> HangsUp(Web web, string dir)
    {
        web.HangUps = 0;
        await RecordingService.RecordAsync(Rec(dir, "hangup", 6), web.Base + "/hangup.ts", CancellationToken.None);
        return web.HangUps is >= 1 and <= 6 ? null : $"the provider was asked {web.HangUps} times in 6 seconds";
    }

    static async Task<string> Guides(Web web, string dir)
    {
        var dest = Path.Combine(dir, "epg.xml");
        var urls = new[] { web.Base + "/guide/a", web.Base + "/guide/b" };
        async Task<string> Update() { await EpgService.DownloadAllAsync(urls, dest, CancellationToken.None); return File.ReadAllText(dest); }
        string got = "";
        bool Has(params string[] titles) => titles.All(t => got.Split(t).Length == 2); // each exactly once
        got = await Update();
        if (!Has("Show a1", "Show b1") || got.Contains("Shared from b")) return "the two guides weren't combined";
        web.GuideDown = "a"; web.GuideRound = 2;
        for (int go = 0; go < 2; go++) // (twice: it has to carry on standing in)
        {
            got = await Update();
            if (!Has("Show a1", "Show b2", "Shared from a")) return $"with the first guide down (update {go + 1}), its listings were lost";
        }
        web.GuideDown = null; web.GuideRound = 3;
        got = await Update();
        return Has("Show a3", "Show b3") && !got.Contains("Show a1") ? null : "with both back, the old listings were still there";
    }

    /// <summary>A pretend provider.</summary>
    sealed class Web : IDisposable
    {
        public const int PiecePackets = 50;
        readonly HttpListener _http = new();
        public string Base { get; }
        public volatile string Films = "[]", GuideDown;
        public volatile int GuideRound = 1;
        public int HangUps;
        DateTime _hls;
        public void StartHls() => _hls = DateTime.UtcNow;

        public Web()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            Base = $"http://127.0.0.1:{((IPEndPoint)l.LocalEndpoint).Port}";
            l.Stop();
            _http.Prefixes.Add(Base + "/");
            _http.Start();
            _ = Task.Run(async () =>
            {
                while (_http.IsListening)
                {
                    HttpListenerContext c;
                    try { c = await _http.GetContextAsync(); } catch { return; }
                    _ = Task.Run(() => Serve(c));
                }
            });
        }

        public void Dispose() { try { _http.Stop(); _http.Close(); } catch { } }

        async Task Serve(HttpListenerContext c)
        {
            try
            {
                var path = c.Request.Url!.AbsolutePath;
                byte[] body;
                if (path == "/player_api.php") body = Encoding.UTF8.GetBytes(Films);
                else if (path == "/silent")
                {
                    c.Response.ContentLength64 = 1000;
                    c.Response.OutputStream.Write(new byte[10]);
                    c.Response.OutputStream.Flush();
                    await Task.Delay(15_000);
                    c.Response.Abort();
                    return;
                }
                else if (path == "/hangup.ts") { Interlocked.Increment(ref HangUps); body = Array.Empty<byte>(); }
                else if (path is "/live/list.m3u8" or "/live/unlabelled")
                    // The channel's address leads to its best quality.
                    body = Encoding.UTF8.GetBytes("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=100,CODECS=\"a,b\"\nlow/none.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=900\nhigh/list.m3u8\n");
                else if (path == "/live/high/list.m3u8")
                {
                    int first = 1 + (int)(DateTime.UtcNow - _hls).TotalSeconds; // a new piece every second, four listed
                    var t = $"#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXT-X-MEDIA-SEQUENCE:{first}\n";
                    for (int i = 0; i < 4; i++) t += $"#EXTINF:1.0,\npiece{first + i}.ts\n";
                    body = Encoding.UTF8.GetBytes(t);
                }
                else if (path.StartsWith("/live/high/piece")) body = Piece(int.Parse(path["/live/high/piece".Length..^3]));
                else if (path.StartsWith("/guide/") && path[7..] != GuideDown) body = Encoding.UTF8.GetBytes(Guide(path[7..]));
                else { c.Response.StatusCode = 404; c.Response.Close(); return; }
                c.Response.ContentLength64 = body.Length;
                c.Response.OutputStream.Write(body);
                c.Response.Close();
            }
            catch { try { c.Response.Abort(); } catch { } }
        }

        string Guide(string which)
        {
            string P(string ch, string title) => $"<programme start=\"20300101000000 +0000\" stop=\"20300101010000 +0000\" channel=\"{ch}\"><title>{title}</title></programme>";
            return $"<?xml version=\"1.0\"?><tv><channel id=\"{which}.uk\"><display-name>{which}</display-name></channel><channel id=\"both.uk\"><display-name>Both</display-name></channel>"
                + P(which + ".uk", $"Show {which}{GuideRound}") + P("both.uk", "Shared from " + which) + "</tv>";
        }

        /// <summary>A second of pretend video: whole packets marked with the piece's number, the clock running on.</summary>
        static byte[] Piece(int n)
        {
            var b = new byte[PiecePackets * 188];
            for (int i = 0; i < PiecePackets; i++)
            {
                var p = b.AsSpan(i * 188, 188);
                p[0] = 0x47; p[1] = 0x01; p[2] = 0x00; p[3] = 0x10;
                if (i % 5 == 0)
                {
                    long clock = n * 90_000L + i * 1800L;
                    p[3] = 0x30; p[4] = 7; p[5] = 0x10;
                    p[6] = (byte)(clock >> 25); p[7] = (byte)(clock >> 17); p[8] = (byte)(clock >> 9); p[9] = (byte)(clock >> 1); p[10] = (byte)((clock & 1) << 7);
                }
                p[100] = (byte)n;
            }
            return b;
        }
    }
}
