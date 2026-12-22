using System.Globalization;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace Dingus.Services;

/// <summary>A stream Dingus can't record however many times it tries (so it says why, instead of trying again).</summary>
public sealed class CannotRecordException : Exception
{
    public CannotRecordException(string why) : base(why) { }
}

/// <summary>
/// Follows a live HLS channel (.m3u8): the address gives a short list of a few seconds of video at a time, re-read as it
/// moves on, and each new piece is downloaded in turn. Used for recordings – the player reads HLS by itself.
/// </summary>
public static class HlsRecorder
{
    static readonly Regex AttrRx = new(@"([A-Z0-9\-]+)=(?:""([^""]*)""|([^,]*))", RegexOptions.Compiled);

    public static bool LooksLikeHls(string contentType, Uri address) =>
        (contentType ?? "").Contains("mpegurl", StringComparison.OrdinalIgnoreCase) ||
        address?.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) == true;

    /// <param name="write">Given each piece of video in order; true when it doesn't follow straight on from the one before.</param>
    /// <param name="stop">Asked between pieces: true ends it quietly (the kill switch).</param>
    public static async Task RunAsync(HttpClient client, string url, Func<byte[], bool, Task> write, Func<bool> stop, CancellationToken ct)
    {
        var (text, at) = await TextAsync(client, new Uri(url), ct);
        for (int depth = 0; Best(text) is { } best; depth++)
        {
            if (depth > 3) throw new CannotRecordException("the channel's HLS address only leads to other addresses");
            (text, at) = await TextAsync(client, new Uri(at, best), ct);
        }

        long next = -1; // the number of the next piece to get
        bool join = true;
        var keys = new Dictionary<string, byte[]>();
        var lastNew = DateTime.UtcNow;
        while (!stop())
        {
            if (!text.TrimStart('\uFEFF', ' ', '\r', '\n').StartsWith("#EXTM3U")) throw new IOException("the channel's HLS list wasn't one");
            var (pieces, target, ended) = Parse(text);
            if (pieces.Count > 0)
            {
                long last = pieces[^1].Number;
                // Starting: just behind live, as a player would. The numbering went back (the channel restarted): likewise.
                if (next < 0 || last < next - 1) { next = pieces[Math.Max(0, pieces.Count - 3)].Number; join = true; }
                else if (pieces[0].Number > next) { next = pieces[0].Number; join = true; } // fell behind: a gap
                foreach (var p in pieces.Where(p => p.Number >= next))
                {
                    if (stop()) return;
                    byte[] data = null;
                    for (int go = 0; data == null; go++)
                    {
                        try { data = await BytesAsync(client, new Uri(at, p.Address), ct); }
                        catch (Exception ex) when (!ct.IsCancellationRequested && go < 1) { Log.Info("HLS piece: " + ex.Message); await Task.Delay(500, ct); }
                    }
                    if (p.Key != null)
                    {
                        if (!keys.TryGetValue(p.Key, out var key)) keys[p.Key] = key = await BytesAsync(client, new Uri(at, p.Key), ct);
                        using var aes = System.Security.Cryptography.Aes.Create();
                        aes.Key = key;
                        data = aes.DecryptCbc(data, p.Iv);
                    }
                    await write(data, join || p.Break);
                    join = false;
                    next = p.Number + 1;
                    lastNew = DateTime.UtcNow;
                }
            }
            if (ended) return;
            if (DateTime.UtcNow - lastNew > TimeSpan.FromSeconds(Math.Max(30, target * 4))) throw new IOException("the channel stopped sending");
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(target / 2, 0.5, 5)), ct);
            (text, at) = await TextAsync(client, at, ct);
        }
    }

    internal record Piece(long Number, string Address, string Key, byte[] Iv, bool Break);

    internal static (List<Piece> Pieces, double Target, bool Ended) Parse(string text)
    {
        var list = new List<Piece>();
        long n = 0;
        double target = 6;
        bool ended = false, brk = false;
        string key = null; byte[] iv = null;
        foreach (var raw in text.Split('\n'))
        {
            var l = raw.Trim();
            if (l.Length == 0) continue;
            if (l.StartsWith("#EXT-X-MEDIA-SEQUENCE:")) long.TryParse(l[22..].Trim(), out n);
            else if (l.StartsWith("#EXT-X-TARGETDURATION:")) { if (double.TryParse(l[22..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var t)) target = t; }
            else if (l.StartsWith("#EXT-X-ENDLIST")) ended = true;
            else if (l == "#EXT-X-DISCONTINUITY") brk = true;
            else if (l.StartsWith("#EXT-X-MAP")) throw new CannotRecordException("this channel's format can't be recorded");
            else if (l.StartsWith("#EXT-X-KEY:"))
            {
                var a = Attrs(l[11..]);
                var method = a.GetValueOrDefault("METHOD");
                if (method == "NONE") { key = null; iv = null; }
                else if (method == "AES-128" && a.TryGetValue("URI", out key))
                    iv = a.TryGetValue("IV", out var hex) && hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Convert.FromHexString(hex[2..].PadLeft(32, '0')) : null;
                else throw new CannotRecordException("this channel is copy-protected");
            }
            else if (l[0] != '#')
            {
                var v = iv;
                if (key != null && v == null)
                {
                    v = new byte[16]; // no IV given: the piece's number
                    System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(v.AsSpan(8), n);
                }
                list.Add(new Piece(n++, l, key, v, brk));
                brk = false;
            }
        }
        return (list, target, ended);
    }

    /// <summary>The best-quality address when the text is a list of qualities, else null.</summary>
    internal static string Best(string text)
    {
        string best = null;
        long most = -1, now = -1;
        foreach (var raw in text.Split('\n'))
        {
            var l = raw.Trim();
            if (l.StartsWith("#EXT-X-STREAM-INF:")) now = long.TryParse(Attrs(l[18..]).GetValueOrDefault("BANDWIDTH"), out var b) ? b : 0;
            else if (l.Length > 0 && l[0] != '#' && now >= 0) { if (now > most) { most = now; best = l; } now = -1; }
        }
        return best;
    }

    static Dictionary<string, string> Attrs(string s)
    {
        var d = new Dictionary<string, string>();
        foreach (Match m in AttrRx.Matches(s)) d[m.Groups[1].Value] = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value.Trim();
        return d;
    }

    static async Task<(string Text, Uri At)> TextAsync(HttpClient client, Uri u, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        using var resp = await client.GetAsync(u, cts.Token);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadAsStringAsync(cts.Token), resp.RequestMessage?.RequestUri ?? u);
    }

    static async Task<byte[]> BytesAsync(HttpClient client, Uri u, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(45));
        return await client.GetByteArrayAsync(u, cts.Token);
    }
}
