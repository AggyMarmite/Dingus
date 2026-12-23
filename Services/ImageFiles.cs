using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace Dingus.Services;

/// <summary>
/// The disk side of logos and posters, shared by the Windows and Linux image loaders: downloads each picture once
/// into the image cache and hands back its file. When several cards want the same picture at the same moment
/// (the same crest on five games, a logo on many rows) they all wait for one download – before, each fetched its
/// own copy, and replacing the file while another card was reading it could leave that card blank.
/// </summary>
public static class ImageFiles
{
    static readonly SemaphoreSlim Gate = new(6);
    static readonly SemaphoreSlim SlowGate = new(2); // for servers that aren't answering, so the rest don't wait behind them
    static readonly Dictionary<string, Task<string>> InFlight = new();

    public static string PathFor(string url) =>
        Path.Combine(AppPaths.ImageCache, Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(url))));

    // ------------------------------------------------------------------ ones that didn't work

    static readonly Dictionary<string, (DateTime Until, bool Lasting)> Bad = new();

    /// <summary>A picture that didn't work isn't asked for again straight away: a minute when it was the connection (a VPN
    /// switching, Wi-Fi dropping), six hours when it's the picture itself (gone, or a kind that can't be shown).</summary>
    public static void Failed(string url, bool lasting)
    {
        lock (Bad) Bad[url] = (DateTime.UtcNow + (lasting ? TimeSpan.FromHours(6) : TimeSpan.FromSeconds(60)), lasting);
    }

    public static bool HasFailed(string url)
    {
        lock (Bad)
        {
            if (!Bad.TryGetValue(url, out var b)) return false;
            if (DateTime.UtcNow < b.Until) return true;
            Bad.Remove(url);
            return false;
        }
    }

    /// <summary>It was the connection, so it's worth trying again while it's still on screen.</summary>
    public static bool WorthRetrying(string url) { lock (Bad) return Bad.TryGetValue(url, out var b) && !b.Lasting; }

    public static void ForgetFailures() { lock (Bad) { Bad.Clear(); Silent.Clear(); } }

    // ------------------------------------------------------------------ servers that aren't answering

    const int SilentAfter = 3;
    static readonly Dictionary<string, (int InARow, DateTime RestUntil)> Silent = new();

    static string Server(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Authority : "";

    /// <summary>Notes whether a picture's server answered. After three in a row that it didn't, it's left alone for half a
    /// minute at a time (less than <see cref="Failed"/> waits, so pictures still come back as soon as they're due).</summary>
    internal static void Answered(string url, bool yes)
    {
        var s = Server(url);
        lock (Bad)
        {
            if (yes) { Silent.Remove(s); return; }
            int n = (Silent.TryGetValue(s, out var x) ? x.InARow : 0) + 1;
            Silent[s] = (n, n >= SilentAfter ? DateTime.UtcNow.AddSeconds(30) : default);
        }
    }

    static bool IsSilent(string url) { lock (Bad) return Silent.TryGetValue(Server(url), out var x) && x.InARow >= SilentAfter; }

    internal static bool Resting(string url) { lock (Bad) return Silent.TryGetValue(Server(url), out var x) && DateTime.UtcNow < x.RestUntil; }

    /// <summary>How long to wait before the nth try for a picture still on screen (0 = no more).</summary>
    public static TimeSpan RetryAfter(int n) => n switch { 0 => TimeSpan.FromSeconds(61), 1 => TimeSpan.FromMinutes(3), 2 => TimeSpan.FromMinutes(10), _ => TimeSpan.Zero };

    /// <summary>The picture's file in the cache (downloading it first if needed), or null if it couldn't be fetched.</summary>
    public static Task<string> EnsureAsync(string url)
    {
        var path = PathFor(url);
        if (File.Exists(path)) return Task.FromResult(path);
        lock (InFlight)
        {
            if (InFlight.TryGetValue(path, out var running)) return running;
            var t = DownloadAsync(url, path);
            InFlight[path] = t;
            _ = t.ContinueWith(_ => { lock (InFlight) InFlight.Remove(path); }, TaskScheduler.Default);
            return t;
        }
    }

    static async Task<string> DownloadAsync(string url, string path)
    {
        var gate = IsSilent(url) ? SlowGate : Gate;
        await gate.WaitAsync().ConfigureAwait(false);
        if (gate == Gate && IsSilent(url)) // (it stopped answering while this one was waiting)
        {
            gate.Release();
            gate = SlowGate;
            await gate.WaitAsync().ConfigureAwait(false);
        }
        try
        {
            if (File.Exists(path)) return path;
            if (Resting(url)) { Failed(url, lasting: false); return null; }
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var bytes = await Http.Client.GetByteArrayAsync(url, cts.Token).ConfigureAwait(false);
            Answered(url, true);
            if (bytes.Length < 32) { Failed(url, lasting: true); return null; }
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(tmp, bytes).ConfigureAwait(false);
            try { File.Move(tmp, path, true); }
            catch (IOException) when (File.Exists(path)) { try { File.Delete(tmp); } catch { } } // someone else's copy is there
            return path;
        }
        catch (Exception ex)
        {
            if (ex is HttpRequestException { StatusCode: null } or OperationCanceledException) Answered(url, false);
            else if (ex is HttpRequestException) Answered(url, true); // (an error is still an answer)
            // (The server says it isn't there: no use asking again for a while. Anything else is the connection.)
            Failed(url, lasting: ex is HttpRequestException { StatusCode: >= System.Net.HttpStatusCode.BadRequest and < System.Net.HttpStatusCode.InternalServerError });
            return null;
        }
        finally { gate.Release(); }
    }
}
