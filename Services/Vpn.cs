using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using Dingus.Models;

namespace Dingus.Services;

/// <summary>What each computer uses to bring a WireGuard tunnel up and down (WireGuard for Windows, NetworkManager on Linux).</summary>
public interface IVpnBackend
{
    /// <summary>Null when it can be used; otherwise what's missing, in plain English.</summary>
    string Problem { get; }
    /// <summary>One-time set-up (it may ask for permission). True when ready.</summary>
    Task<bool> PrepareAsync();
    /// <summary>Brings the tunnel up with this WireGuard config (replacing any location already connected).</summary>
    Task<bool> UpAsync(string config, CancellationToken ct);
    Task DownAsync();
    /// <summary>Whether the tunnel is up as far as the computer knows.</summary>
    Task<bool> IsUpAsync();
}

/// <summary>
/// Dingus's own VPN for Windows and Linux, as on the Fire TV: WireGuard config files from your VPN company (one per
/// location), connect / switch / off, checked every 10 seconds, reconnected when it drops, and – when your playlist or a
/// channel stops working through a location – it keeps trying other locations by itself until one works.
/// Shared by both apps; each has a small backend that actually brings the tunnel up.
/// </summary>
public static partial class Vpn
{
    public enum State { Off, Connecting, On, Searching, Dropped }

    public record Location(string Name, string File);

    private static partial IVpnBackend CreateBackend();
    static IVpnBackend _backend;
    public static IVpnBackend Backend => _backend ??= CreateBackend();

    static AppSettings S => SettingsStore.Current;

    public static State Status { get; private set; } = State.Off;
    /// <summary>The location in use (or being tried).</summary>
    public static Location Current { get; private set; }
    /// <summary>A short line for the title bar and Settings ("UK London", "Trying Netherlands Amsterdam… · 7 tried so far").</summary>
    public static string Note { get; private set; } = "";

    /// <summary>Something changed (status, location, note). Raised on a background thread – screens move to their own.</summary>
    public static event Action Changed;
    /// <summary>Now connected to a (new) location that works: streams that stopped can start again.</summary>
    public static event Action Switched;

    static readonly SemaphoreSlim Gate = new(1, 1);
    static CancellationTokenSource _searchCts;
    static Timer _watch;

    // ------------------------------------------------------------------ locations (config files)

    public static string Folder
    {
        get
        {
            var d = Path.Combine(AppPaths.Root, "vpn");
            Directory.CreateDirectory(d);
            OnlyYou(d);
            return d;
        }
    }

    /// <summary>These files hold your VPN key: on Linux and Mac nobody else with an account on the computer may read them
    /// (on Windows your own folders are private already).</summary>
    static void OnlyYou(string folder)
    {
#if LINUX
        const UnixFileMode mine = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        try { if (File.GetUnixFileMode(folder) != mine) File.SetUnixFileMode(folder, mine); } catch (Exception ex) { Log.Error(ex); }
#endif
    }

    public static List<Location> Locations() =>
        Directory.GetFiles(Folder, "*.conf").Select(f => new Location(Pretty(Path.GetFileNameWithoutExtension(f)), f))
            .OrderBy(l => l.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <summary>"uk-london_wg" → "UK London".</summary>
    static string Pretty(string name)
    {
        var words = Regex.Split(name.Replace('_', ' ').Replace('-', ' '), @"\s+").Where(w => w.Length > 0 && !w.Equals("wg", StringComparison.OrdinalIgnoreCase)).ToList();
        return string.Join(" ", words.Select(w => w.Length <= 3 && w.All(char.IsLetter) && w.ToLowerInvariant() is "uk" or "us" or "usa" or "uae" ? w.ToUpperInvariant()
            : char.ToUpperInvariant(w[0]) + w[1..])).Trim() is { Length: > 0 } s ? s : name;
    }

    /// <summary>Copies WireGuard config files in (from Add files… or dropped on Settings). Returns how many were added.</summary>
    public static int AddFiles(IEnumerable<string> paths)
    {
        int n = 0;
        foreach (var p in paths)
        {
            try
            {
                var text = File.ReadAllText(p);
                if (!text.Contains("[Interface]", StringComparison.OrdinalIgnoreCase) || !text.Contains("[Peer]", StringComparison.OrdinalIgnoreCase)) continue;
                File.WriteAllText(Path.Combine(Folder, Path.GetFileName(p).EndsWith(".conf", StringComparison.OrdinalIgnoreCase) ? Path.GetFileName(p) : Path.GetFileName(p) + ".conf"), text);
                n++;
            }
            catch (Exception ex) { Log.Error(ex); }
        }
        Raise();
        return n;
    }

    public static void RemoveLocation(Location l)
    {
        try { File.Delete(l.File); } catch (Exception ex) { Log.Error(ex); }
        Raise();
    }

    static string DnsFor(string choice) => choice switch
    {
        "cloudflare" => "1.1.1.1, 1.0.0.1",
        "google" => "8.8.8.8, 8.8.4.4",
        "quad9" => "9.9.9.9, 149.112.112.112",
        null or "" or "own" => null,
        var custom => custom,
    };

    /// <summary>The config to bring up: the location's file, with the DNS setting applied.</summary>
    internal static string ConfigFor(Location l)
    {
        var text = File.ReadAllText(l.File).Replace("\r\n", "\n");
        // Lines only Linux's wg-quick understands (scripts, routing table, saving): NetworkManager won't import a file
        // with them, and WireGuard for Windows refuses to start the tunnel unless scripts are switched on for the whole PC.
        text = Regex.Replace(text, @"^\s*(PreUp|PostUp|PreDown|PostDown|Table|SaveConfig)\s*=.*$\n?", "", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        var dns = DnsFor(S.VpnDns);
        if (dns != null)
        {
            text = Regex.Replace(text, @"^\s*DNS\s*=.*$\n?", "", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"(\[Interface\][^\n]*\n)", $"$1DNS = {dns}\n", RegexOptions.IgnoreCase);
        }
        return text;
    }

    // ------------------------------------------------------------------ on, off, switching

    static void Set(State s, string note = null)
    {
        Status = s;
        Note = note ?? s switch
        {
            State.On => Current?.Name ?? "Connected",
            State.Connecting => $"Connecting to {Current?.Name}…",
            State.Searching => "Finding a location…",
            State.Dropped => "Reconnecting…",
            _ => "Off",
        };
        Raise();
    }

    static void Raise() { try { Changed?.Invoke(); } catch (Exception ex) { Log.Error(ex); } }

    /// <summary>Called when Dingus starts: connects if "Connect when Dingus starts" is on.</summary>
    public static void Startup()
    {
        _watch ??= new Timer(_ => _ = WatchAsync(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        if (S.VpnOn && S.VpnConnectOnStart && Locations().Count > 0) { _ = TurnOnAsync(atStart: true); return; }
        if (S.VpnOn) { S.VpnOn = false; SettingsStore.Save(); }
        // Not connecting now: make sure no tunnel was left up from last time (it would still cover the whole PC
        // while Dingus says the VPN is off).
        if (Backend.Problem == null)
            _ = Task.Run(async () => { try { if (await Backend.IsUpAsync()) await Backend.DownAsync(); } catch (Exception ex) { Log.Error(ex); } });
    }

    /// <summary>
    /// Dingus is closing: the tunnel comes down with it, so the PC isn't left on the VPN without Dingus. (Whether it was
    /// on is kept, so "Connect when Dingus starts" turns it back on next time.) Waits a few seconds at most.
    /// </summary>
    public static void Shutdown()
    {
        _searchCts?.Cancel();
        _watch?.Dispose();
        if (Status == State.Off && !S.VpnOn) return;
        try { Task.Run(() => Backend.DownAsync()).Wait(TimeSpan.FromSeconds(8)); }
        catch (Exception ex) { Log.Error(ex); }
    }

    /// <summary>Counts each time you turn it on, off or pick a location: a check or a reconnection that began before that
    /// was about the old one, so it changes nothing.</summary>
    static int _turn;

    /// <summary>
    /// Turns the VPN on with the chosen location (or the first). Returns a problem to show, or null. When it doesn't
    /// connect (and it isn't to look for another location) it's off again – except when Dingus has just started
    /// (<paramref name="atStart"/>: the internet may not be up yet) or the kill switch is on: then it stays on and keeps
    /// trying, because turning itself off would let everything play outside it.
    /// </summary>
    public static async Task<string> TurnOnAsync(Location pick = null, bool atStart = false)
    {
        DidNotStart = false;
        int turn = Interlocked.Increment(ref _turn);
        // Can't start: it's off, and the switch in Settings says so (it stayed on while the status said Off).
        if (Backend.Problem is { } problem)
        {
            if (!atStart || !S.VpnKillSwitch) { NotOn(); return problem; }
            Current = null;
            Set(State.Dropped, "The VPN can't start – see Settings → VPN");
            return problem;
        }
        var all = Locations();
        if (all.Count == 0) { NotOn(); return "Add your VPN company's WireGuard config files first."; }
        var loc = pick ?? all.FirstOrDefault(l => l.Name == S.VpnLocation) ?? all[0];
        S.VpnOn = true;
        S.VpnLocation = loc.Name;
        SettingsStore.Save();
        _searchCts?.Cancel();
        if (!await Backend.PrepareAsync())
        {
            var refused = Backend.Problem ?? "The VPN couldn't be set up – permission wasn't given.";
            if (turn != _turn) return null;
            if (!atStart || !S.VpnKillSwitch) { NotOn(); return refused; }
            Current = null;
            Set(State.Dropped, "The VPN can't start – see Settings → VPN");
            return refused;
        }
        var (ok, why) = await ConnectAsync(loc, checkPlaylist: true, CancellationToken.None, turn: turn);
        if (ok || turn != _turn) return null; // (turned off, or another location picked, meanwhile)
        if (S.VpnAutoFind) { StartSearch(loc); return null; }
        if (atStart || S.VpnKillSwitch)
        {
            _drops = 0;
            _nextTryUtc = DateTime.UtcNow.AddSeconds(5);
            Set(State.Dropped, $"{why}  ·  still trying");
            return atStart ? null : why + ". It keeps trying" + (S.VpnKillSwitch ? ", and nothing plays until it connects – turn the VPN off to watch without it." : ".");
        }
        // Didn't work and it isn't to look for another: off again, rather than on in name only.
        try { await Backend.DownAsync(); } catch (Exception ex) { Log.Error(ex); }
        Current = null;
        NotOn();
        return why;
    }

    /// <summary>The last try at turning it on didn't work, so it's off (not because you switched it off).</summary>
    public static bool DidNotStart { get; private set; }

    static void NotOn()
    {
        DidNotStart = true;
        S.VpnOn = false;
        SettingsStore.Save();
        Set(State.Off);
    }

    public static async Task TurnOffAsync()
    {
        DidNotStart = false;
        Interlocked.Increment(ref _turn);
        _searchCts?.Cancel();
        S.VpnOn = false;
        SettingsStore.Save();
        int turn = _turn;
        await Gate.WaitAsync();
        try
        {
            if (turn != _turn) return; // (turned on again while this waited its turn)
            await Backend.DownAsync();
        }
        catch (Exception ex) { Log.Error(ex); }
        finally { Gate.Release(); }
        if (turn != _turn) return;
        Current = null;
        Set(State.Off);
        Switched?.Invoke();
    }

    /// <summary>Connects to one location and checks it really works (and that your playlist answers through it).</summary>
    static async Task<(bool Ok, string Why)> ConnectAsync(Location loc, bool checkPlaylist, CancellationToken ct, string note = null, int? turn = null)
    {
        await Gate.WaitAsync(ct);
        try
        {
            if (!S.VpnOn || (turn != null && turn != _turn)) return (false, "The VPN was turned off"); // (while this waited its turn)
            Current = loc;
            Set(note != null ? State.Searching : State.Connecting, note);
            if (!await Backend.UpAsync(ConfigFor(loc), ct)) return (false, $"{loc.Name} didn't connect");
            // Genuinely connected: the internet answers through it (only then does it say connected).
            if (!await AnswersAsync("https://connectivitycheck.gstatic.com/generate_204", 12, ct)) return (false, $"{loc.Name} connected but nothing gets through");
            if (checkPlaylist && !await PlaylistWorksAsync(ct)) return (false, $"{loc.Name} doesn't work with your playlist");
            S.VpnLocation = loc.Name;
            Remember(loc);
            SettingsStore.Save();
            Set(State.On);
            _ = Task.Run(async () => { await DataService.Instance.SignInNowAsync(); Switched?.Invoke(); });
            return (true, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log.Error(ex); return (false, $"{loc.Name}: {Http.Friendly(ex)}"); }
        finally { Gate.Release(); }
    }

    /// <summary>(Self-test: stands in for the internet.)</summary>
    static Func<bool> _pretendInternet;

    static async Task<bool> AnswersAsync(string url, int seconds, CancellationToken ct)
    {
        if (_pretendInternet != null) return _pretendInternet();
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            try
            {
                using var c = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                using var r = await c.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { await Task.Delay(1500, ct); }
        }
        return false;
    }

    /// <summary>The playlist signs in through this location, and the last channel you watched (or another) starts.</summary>
    /// <summary>
    /// The playlist works through the location in use: it signs in, and channels start – any one of up to three
    /// (the last one you watched and two others, never <paramref name="exclude"/>), so one dead channel can't make a
    /// good location look blocked. A wrong login or a server error isn't the location's fault, so it counts as working.
    /// </summary>
    static async Task<bool> PlaylistWorksAsync(CancellationToken ct, string exclude = null)
    {
        var ds = DataService.Instance;
        var p = ds.Active;
        if (p == null) return true;
        if (p.Type == PlaylistType.Xtream)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                var acc = await new XtreamClient(p).LoginAsync(cts.Token);
                // Every connection in use (another device watching): channels can't be tried without one, so signing
                // in through this location is the test – it did.
                if (acc != null && acc.MaxConnections > 0 && acc.ActiveConnections >= acc.MaxConnections) return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (Failover.Refused(ex) || Unreachable(ex)) { return false; }
            catch (Exception ex) { Log.Error(ex); } // (not this location's doing: carry on to the channels)
        }
        var chans = ds.Catalog.Channels;
        if (chans.Count == 0) return true;
        var urls = new List<string>();
        void Try(Channel c)
        {
            var u = c == null ? null : ds.StreamUrl(c);
            if (u != null && u != exclude && !urls.Contains(u)) urls.Add(u);
        }
        Try(chans.FirstOrDefault(c => c.Id == S.LastChannelId));
        for (int n = 0; n < 12 && urls.Count < 3; n++) Try(chans[Random.Shared.Next(chans.Count)]);
        if (urls.Count == 0) return true;
        foreach (var url in urls)
        {
            try
            {
                using var c = new HttpClient { Timeout = TimeSpan.FromSeconds(7) };
                c.DefaultRequestHeaders.UserAgent.ParseAdd("VLC/3.0.20 LibVLC/3.0.20");
                using var r = await c.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                int code = (int)r.StatusCode;
                if (code is >= 200 and < 400) return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }
        return false;
    }

    static bool Unreachable(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException or TimeoutException or IOException or System.Net.Sockets.SocketException
        || Failover.IsDown(ex);

    /// <summary>
    /// A channel failed through the VPN: is it the location (look for another), or just that channel? True only when
    /// the playlist itself doesn't work through this location – the login is refused, or no other channel starts.
    /// </summary>
    public static async Task<bool> LocationBlockedAsync(string failingUrl)
    {
        if (!S.VpnOn || !S.VpnAutoFind || Status != State.On || DateTime.UtcNow < _restUntilUtc) return false;
        try { return !await PlaylistWorksAsync(CancellationToken.None, failingUrl); }
        catch (Exception ex) { Log.Error(ex); return false; }
    }

    static void Remember(Location loc)
    {
        var l = S.VpnWorked;
        l.Remove(loc.Name);
        l.Insert(0, loc.Name);
        if (l.Count > 20) l.RemoveRange(20, l.Count - 20);
    }

    // ------------------------------------------------------------------ keeping it working

    static int _drops;
    static DateTime _nextTryUtc;

    /// <summary>Every 10 seconds: still up? If it dropped, reconnect (waiting a little longer each time).</summary>
    static async Task WatchAsync()
    {
        if (Interlocked.Exchange(ref _watching, 1) == 1) return; // (the last check is still going)
        try { await CheckAsync(); }
        catch (Exception ex) { Log.Error(ex); }
        finally { Volatile.Write(ref _watching, 0); }
    }

    static int _watching;

    static async Task CheckAsync()
    {
        int turn = _turn;
        var at = Current;
        if (!S.VpnOn || Status is State.Connecting or State.Searching || at == null) return;
        bool up;
        try { up = await Backend.IsUpAsync() && await AnswersAsync("https://connectivitycheck.gstatic.com/generate_204", 6, CancellationToken.None); }
        catch { up = false; }
        // Turned off, another location picked or a search started while that was being checked: it was about the old one.
        if (turn != _turn || !S.VpnOn || Status is State.Connecting or State.Searching) return;
        if (up)
        {
            _drops = 0;
            if (Status != State.On) { Set(State.On); Switched?.Invoke(); } // back by itself: streams that were held start again
            return;
        }
        if (DateTime.UtcNow < _nextTryUtc) { if (Status != State.Dropped) Set(State.Dropped); return; }
        int[] waits = { 0, 3, 10, 20, 30 }; // (never long: it's back soon after the internet is)
        _nextTryUtc = DateTime.UtcNow.AddSeconds(waits[Math.Min(_drops, waits.Length - 1)]);
        _drops++;
        Set(State.Dropped);
        var (ok, _) = await ConnectAsync(at, checkPlaylist: false, CancellationToken.None, turn: turn);
        if (ok || turn != _turn || !S.VpnOn || Status == State.Searching) return;
        if (S.VpnAutoFind && _drops >= 3 && DateTime.UtcNow >= _restUntilUtc) { StartSearch(at); return; }
        // Still down: tried again at the next check. (It was left saying "Connecting…", which these checks leave alone –
        // so after one failed go it never tried again.)
        Set(State.Dropped);
    }

    /// <summary>The playlist or a stream isn't working through the VPN: look for a location that works (when that's on).</summary>
    public static void Blocked()
    {
        if (!S.VpnOn || !S.VpnAutoFind || Status == State.Searching || DateTime.UtcNow < _restUntilUtc) return;
        StartSearch(Current);
    }

    /// <summary>After a full round where no location worked: the playlist itself is most likely down, so no more switching until then.</summary>
    static DateTime _restUntilUtc;

    static TimeSpan RetryEvery = TimeSpan.FromSeconds(20);

    public static bool Searching => Status == State.Searching;

    /// <summary>Keeps trying other locations, a few at a time, until one works with the playlist (or the VPN's turned off).</summary>
    /// <summary>
    /// Tries other locations, best first, until one works with the playlist. If a whole round finds none, the
    /// playlist itself is most likely down (not the VPN): it goes back to where it started and rests for 10 minutes –
    /// no more switching, which on a computer changes the whole PC's connection – then checks again, and only if the
    /// playlist still doesn't work there does it try another round. Stops when the VPN is turned off.
    /// </summary>
    static void StartSearch(Location from)
    {
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            int tried = 0;
            var ct = cts.Token;
            try
            {
                while (!ct.IsCancellationRequested && S.VpnOn)
                {
                    var all = Locations();
                    if (all.Count == 0) { Set(State.Dropped, "No locations to try  ·  add one in Settings → VPN"); return; }
                    // Ones that worked before first, then the rest; the one that just failed last.
                    var order = all.OrderBy(l => S.VpnWorked.IndexOf(l.Name) is var i && i >= 0 ? i : 1000)
                        .ThenBy(l => l.Name == from?.Name ? 1 : 0).ToList();
                    foreach (var loc in order)
                    {
                        if (ct.IsCancellationRequested || !S.VpnOn) return;
                        tried++;
                        var (ok, _) = await ConnectAsync(loc, checkPlaylist: true, ct, $"Trying {loc.Name}…  ·  {tried} tried so far");
                        if (ok) return;
                    }
                    if (ct.IsCancellationRequested || !S.VpnOn) return;

                    // None worked: most likely the playlist is down, not the location. Back to where it started and rest.
                    var home = from != null && all.Any(l => l.Name == from.Name) ? all.First(l => l.Name == from.Name) : order[0];
                    _restUntilUtc = DateTime.UtcNow.AddMinutes(10);
                    var (back, _) = await ConnectAsync(home, checkPlaylist: false, ct);
                    if (ct.IsCancellationRequested || !S.VpnOn) return;
                    if (back) Set(State.On, $"{home.Name}  ·  your playlist isn't answering through any location – it may be down. Checking again in 10 minutes");
                    else Set(State.Searching, $"None worked yet  ·  {tried} tried  ·  still trying");
                    // Not even connected anywhere: more likely the internet's down than every location. Tried again every
                    // 20 seconds, so it's back soon after the internet is, not up to 10 minutes later.
                    while (!back && DateTime.UtcNow < _restUntilUtc)
                    {
                        await Task.Delay(RetryEvery, ct);
                        (back, _) = await ConnectAsync(home, checkPlaylist: false, ct, $"Trying {home.Name} again…  ·  {tried} tried so far");
                        if (ct.IsCancellationRequested || !S.VpnOn) return;
                        if (back && await PlaylistWorksAsync(ct)) { _restUntilUtc = default; Set(State.On); Switched?.Invoke(); return; }
                        if (!back) Set(State.Searching, $"None worked yet  ·  {tried} tried  ·  still trying");
                    }
                    if (_restUntilUtc - DateTime.UtcNow is { Ticks: > 0 } rest) await Task.Delay(rest, ct);
                    if (Current != null && Status == State.On && await PlaylistWorksAsync(ct))
                    {
                        _restUntilUtc = default;
                        Set(State.On);
                        Switched?.Invoke(); // (it's working again: waiting streams start)
                        return;
                    }
                    _restUntilUtc = default;
                    from = Current ?? home;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Error(ex);
                if (!ct.IsCancellationRequested && S.VpnOn) Set(State.Dropped); // (back to the usual checks, rather than "finding a location" for ever)
            }
        });
    }

    // ------------------------------------------------------------------ self-test

    sealed class PretendVpn : IVpnBackend
    {
        public volatile bool Works = true, Up;
        public int Ups;
        public string Problem => null;
        public Task<bool> PrepareAsync() => Task.FromResult(true);
        public Task<bool> UpAsync(string config, CancellationToken ct) { Interlocked.Increment(ref Ups); Up = Works; return Task.FromResult(Works); }
        public Task DownAsync() { Up = false; return Task.CompletedTask; }
        public Task<bool> IsUpAsync() => Task.FromResult(Up);
    }

    /// <summary>
    /// With a pretend VPN and internet: it reconnects after several failed goes (not just the first), a check that was
    /// under way when it's turned off changes nothing, and with the kill switch on a start that fails keeps holding.
    /// Null when all's well.
    /// </summary>
    internal static async Task<string> SelfTestAsync()
    {
        if (Status != State.Off || S.VpnOn) return "the VPN was already in use";
        var (backend, find, kill, location, worked) = (_backend, S.VpnAutoFind, S.VpnKillSwitch, S.VpnLocation, S.VpnWorked.ToList());
        var conf = Path.Combine(Folder, "selftest-only.conf");
        var fake = new PretendVpn();
        Interlocked.Exchange(ref _watching, 1); // (the real checks wait meanwhile)
        try
        {
            File.WriteAllText(conf, "[Interface]\nPrivateKey = x\n[Peer]\nPublicKey = y\n");
            _backend = fake;
            _pretendInternet = () => fake.Up || !S.VpnOn;
            S.VpnAutoFind = false; S.VpnKillSwitch = false;
            var loc = new Location("Selftest Only", conf);

            // Turned on when nothing works: off again, and it says why.
            fake.Works = false;
            if (await TurnOnAsync(loc) == null || Status != State.Off || S.VpnOn) return $"turned on with nothing working: {Status}, on={S.VpnOn}";
            // The same with the kill switch: still on, still holding.
            S.VpnKillSwitch = true;
            if (await TurnOnAsync(loc) == null || !S.VpnOn || !HoldStreams || Status != State.Dropped) return $"kill switch, nothing working: {Status}, on={S.VpnOn}, holding={HoldStreams}";
            // It goes on trying, time after time, and connects once it can.
            int before = fake.Ups;
            for (int i = 0; i < 4; i++) { _nextTryUtc = default; await CheckAsync(); if (Status != State.Dropped) return $"after failed go {i + 1}: {Status}"; }
            if (fake.Ups - before != 4) return $"4 checks made {fake.Ups - before} tries";
            // (The playlist isn't asked: reconnecting to where it was only needs the internet.)
            fake.Works = true; _nextTryUtc = default;
            await CheckAsync();
            if (Status != State.On || HoldStreams) return $"working again: {Status}, holding={HoldStreams}";
            // Turned off while a check is under way: stays off.
            _pretendInternet = () => { Thread.Sleep(600); return true; };
            var check = Task.Run(CheckAsync);
            await Task.Delay(150);
            await TurnOffAsync();
            await check;
            if (Status != State.Off || fake.Up) return $"turned off during a check: {Status}, up={fake.Up}";
            return null;
        }
        finally
        {
            Interlocked.Increment(ref _turn);
            S.VpnOn = false; (S.VpnAutoFind, S.VpnKillSwitch, S.VpnLocation, S.VpnWorked) = (find, kill, location, worked);
            SettingsStore.Save();
            Current = null; _nextTryUtc = default; _drops = 0;
            Set(State.Off);
            DidNotStart = false;
            _backend = backend; _pretendInternet = null;
            Volatile.Write(ref _watching, 0);
            try { File.Delete(conf); } catch { }
        }
    }

    /// <summary>The kill switch was turned on or off: what's playing (or waiting) follows it straight away.</summary>
    public static void KillSwitchChanged()
    {
        Raise();
        if (S.VpnOn && !S.VpnKillSwitch && Status != State.On) Switched?.Invoke(); // (streams that were held start)
    }

    /// <summary>The kill switch: nothing plays while the VPN is meant to be on but isn't connected.</summary>
    public static bool HoldStreams => S.VpnOn && S.VpnKillSwitch && Status != State.On;
}
