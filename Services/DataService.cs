using System.Net.Http;
using System.Text.Json;
#if LINUX
using Avalonia.Threading;
#else
using System.Windows.Threading;
#endif
using Dingus.Models;

namespace Dingus.Services;

/// <summary>
/// Owns the active playlist's catalogue and guide. Opens instantly from the on-disk cache and
/// refreshes from the provider in the background when the data is out of date.
/// </summary>
public sealed class DataService
{
    public static DataService Instance { get; } = new();

    static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public CatalogData Catalog { get; private set; } = new();
    string _catalogFor; // the playlist Catalog belongs to
    /// <summary>The playlist in use has loaded (not still opening, or showing the one you've just switched from).</summary>
    public bool CatalogReady => Catalog.Channels.Count > 0 && _catalogFor != null && _catalogFor == Active?.Id;
    public EpgData Epg { get; private set; } = EpgData.Empty;

    /// <summary>Swaps in a new guide and releases the old one's description file.</summary>
    void SetEpg(EpgData e)
    {
        var old = Epg;
        Epg = e;
        if (!ReferenceEquals(old, e) && !ReferenceEquals(old, EpgData.Empty)) old.Dispose();
    }
    public XtreamClient Xtream { get; private set; }
    public bool IsBusy { get; private set; }
    /// <summary>True once any playlist load has started (so start-up doesn't start a second one).</summary>
    public bool HasStartedLoading => _gen > 0;

    /// <summary>Raised when channels/films/shows or category visibility change.</summary>
    /// <summary>Speed test only: told how long named pieces of work took (null otherwise – costs nothing).</summary>
    public static Action<string, double> TimingHook;

    /// <summary>Runs <paramref name="work"/>, telling the speed test how long it took.</summary>
    public static T Time<T>(string what, Func<T> work)
    {
        if (TimingHook == null) return work();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { return work(); }
        finally { TimingHook(what, sw.Elapsed.TotalMilliseconds); }
    }

    public static void Time(string what, Action work) => Time(what, () => { work(); return 0; });

    public static async Task<T> TimeAsync<T>(string what, Func<Task<T>> work)
    {
        if (TimingHook == null) return await work();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { return await work(); }
        finally { TimingHook(what, sw.Elapsed.TotalMilliseconds); }
    }

    /// <summary>Raises an event one listener at a time, so the speed test can say which one was slow.</summary>
    static void Raise(Action ev, string what)
    {
        if (ev == null) return;
        if (TimingHook == null) { ev(); return; }
        foreach (Action h in ev.GetInvocationList())
            Time($"{what} → {h.Method.DeclaringType?.Name}.{h.Method.Name}", h);
    }

    public event Action CatalogChanged;
    /// <summary>Only the account details changed (a refresh found the same playlist).</summary>
    public event Action AccountChanged;
    public event Action EpgChanged;
    public event Action<bool, string> BusyChanged;
    /// <summary>True while a playlist is downloading with nothing saved to show yet (first sign-in).</summary>
    public bool IsFirstLoad { get; private set; }
    /// <summary>True while the busy work is the TV guide rather than the playlist.</summary>
    public bool BusyIsGuide { get; private set; }
    public event Action<string> Message;

    int _gen;
    bool _liveHiddenChanged, _launchRefresh;

    /// <summary>Channels the guide needs data for – hidden categories are skipped to save memory.</summary>
    List<Channel> GuideChannels()
    {
        var hidden = HiddenSet("live");
        return hidden.Count == 0 ? Catalog.Channels : Catalog.Channels.Where(c => !hidden.Contains(c.CategoryId)).ToList();
    }
    CancellationTokenSource _cts = new();
    readonly DispatcherTimer _catDebounce;

    readonly DispatcherTimer _autoTimer, _vpnRetry;
    /// <summary>Runs something on the UI thread (the VPN reports from the background).</summary>
#if LINUX
    static readonly Action<Action> _uiPost = a => Avalonia.Threading.Dispatcher.UIThread.Post(a);
#else
    static readonly Action<Action> _uiPost = a => System.Windows.Application.Current?.Dispatcher.BeginInvoke(a);
#endif

    DataService()
    {
        _catDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _catDebounce.Tick += async (_, _) =>
        {
            _catDebounce.Stop();
            Raise(CatalogChanged, "new playlist");
            Memory.CompactSoon();
            // Hidden live categories aren't matched in the guide (saves memory), so re-match after changes.
            if (_liveHiddenChanged) { _liveHiddenChanged = false; await ReloadEpgAsync(); }
        };

        // The VPN found a location that works: try a failed update again.
        _vpnRetry = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _vpnRetry.Tick += async (_, _) => { _vpnRetry.Stop(); if (_refreshFailed && !IsBusy) await RefreshAsync(includeGuide: false); };
        Vpn.Switched += () => _uiPost(OnVpnSwitched);

        // While the app stays open, refresh on the interval chosen in Settings.
        _autoTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(15) };
        _autoTimer.Tick += async (_, _) =>
        {
            var p = Active;
            if (p == null || IsBusy || !S.AutoRefresh) return;
            if (S.BatteryAware && PowerService.OnBattery) return; // save battery: refresh when plugged in
            if (DateTime.UtcNow - p.LastRefreshUtc > TimeSpan.FromHours(S.RefreshIntervalHours))
                await RefreshAsync(includeGuide: false);
            else if (DateTime.UtcNow - p.LastEpgRefreshUtc > TimeSpan.FromHours(S.EpgRefreshHours))
                await RefreshEpgAsync();
        };
        _autoTimer.Start();
    }

    static AppSettings S => SettingsStore.Current;

    public PlaylistConfig Active =>
        S.Playlists.FirstOrDefault(p => p.Id == S.ActivePlaylistId) ?? S.Playlists.FirstOrDefault();

    static string CatalogFile(PlaylistConfig p) => Path.Combine(AppPaths.PlaylistDir(p.Id), "catalog.json");
    public string EpgFile(PlaylistConfig p) => Path.Combine(AppPaths.PlaylistDir(p.Id), "epg.xml");

    void SetBusy(bool busy, string text)
    {
        IsBusy = busy;
        BusyChanged?.Invoke(busy, text);
        // A guide update asked for while busy (the guide sources changed): now, wherever you are in Dingus.
        if (!busy && _epgRedo) { _epgRedo = false; _uiPost(() => _ = RefreshEpgAsync()); }
    }

    bool _epgRedo;

    /// <summary>Updates the TV guide now, or as soon as the update that's running has finished. True if it's now.</summary>
    public bool RefreshEpgSoon()
    {
        if (IsBusy) { _epgRedo = true; return false; }
        _ = RefreshEpgAsync();
        return true;
    }

    // ---------------------------------------------------------------- loading

    /// <param name="refreshNow">True at app launch: always fetch a fresh playlist (when auto refresh is on).</param>
    public async Task LoadActiveAsync(bool refreshNow = false)
    {
        _launchRefresh = refreshNow;
        var gen = ++_gen;
        // Cancel any download still running for the previous playlist, and let it wind down.
        _cts.Cancel();
        _cts = new CancellationTokenSource();
        while (IsBusy) await Task.Delay(100);
        if (gen != _gen) return;

        var p = Active;
        Catalog = new CatalogData();
        _catalogFor = null;
        SetEpg(EpgData.Empty);
        Xtream = null;

        if (p == null)
        {
            HistoryStore.Load(null);
            Raise(CatalogChanged, "new playlist");
            Raise(EpgChanged, "new guide");
            return;
        }

        S.ActivePlaylistId = p.Id;
        if (p.Type == PlaylistType.Xtream) Xtream = new XtreamClient(p);
        HistoryStore.Load(p.Id);

        var cached = await Task.Run(() => Time("playlist: reading the saved copy", () => ReadCatalog(CatalogFile(p))));
        if (gen != _gen) return;
        if (cached != null) { RemoveDividers(cached); MergeCategories(cached); Catalog = cached; _catalogFor = p.Id; }
        Raise(CatalogChanged, "new playlist");
        Memory.CompactSoon();
        Raise(EpgChanged, "new guide");

        bool stale = cached == null || (S.AutoRefresh &&
                     (refreshNow || DateTime.UtcNow - p.LastRefreshUtc > TimeSpan.FromHours(S.RefreshIntervalHours)));
        if (stale)
        {
            // Show the saved channels and guide straight away while the fresh playlist downloads.
            if (cached != null) await ReloadEpgAsync();
            if (gen != _gen) return;
            await RefreshAsync(includeGuide: cached == null);
            return;
        }

        await ReloadEpgAsync();
        if (gen != _gen) return;
        bool noGuide = !File.Exists(EpgFile(p));
        bool epgStale = DateTime.UtcNow - p.LastEpgRefreshUtc > TimeSpan.FromHours(S.EpgRefreshHours);
        if (noGuide || (epgStale && S.AutoRefresh)) await RefreshEpgAsync();
    }

    /// <summary>Re-parses the cached guide file (e.g. after changing the time shift).</summary>
    public async Task ReloadEpgAsync()
    {
        var p = Active;
        if (p == null) return;
        var gen = _gen;
        var file = EpgFile(p);
        if (!File.Exists(file)) return;
        var channels = GuideChannels();
        var shift = S.EpgShiftMinutes;
        var overrides = new Dictionary<string, string>(p.EpgOverrides);
            var epg = await Task.Run(() => EpgService.LoadOrParse(file, channels, shift, overrides));
        if (gen != _gen) return;
        SetEpg(epg);
        Raise(EpgChanged, "new guide");
        Memory.CompactSoon();
    }

    // ---------------------------------------------------------------- refreshing

    /// <param name="includeGuide">True = always re-download the TV guide too (the Refresh button, a new playlist).
    /// False = only re-download the guide when it's missing or older than the guide interval.</param>
    public async Task RefreshAsync(bool includeGuide = true)
    {
        if (IsBusy) return;
        var p = Active;
        if (p == null) return;
        var gen = _gen;
        var ct = _cts.Token;
        bool ok = false, unchanged = false;

        // Full loading screen: nothing saved to show yet, or the refresh you get when the app opens.
        IsFirstLoad = _launchRefresh || (Catalog.Channels.Count == 0 && Catalog.Movies.Count == 0 && Catalog.Series.Count == 0);
        _launchRefresh = false;
        BusyIsGuide = false;
        SetBusy(true, "Connecting…");
        try
        {
            var data = await Failover.LoadAsync(p, () => p.Type == PlaylistType.Xtream ? FetchXtreamAsync(p, ct) : FetchM3uAsync(p, ct), ct);
            if (gen != _gen) return;
            var file = CatalogFile(p);
            bool showingSaved = Catalog.Channels.Count + Catalog.Movies.Count + Catalog.Series.Count > 0;
            // Same as the copy on screen (the usual case when Dingus opens)? Then nothing needs rebuilding – only the
            // account details (connections in use, expiry) are taken from the fresh download.
            bool same = showingSaved && await Task.Run(() => Time("playlist: comparing with the saved copy", () => SameAsSaved(file, data)));
            if (gen != _gen) return;
            p.LastRefreshUtc = DateTime.UtcNow;
            // Something didn't arrive: try again in an hour or so, not tomorrow.
            if (_partMissing) p.LastRefreshUtc -= TimeSpan.FromHours(Math.Max(0, S.RefreshIntervalHours - 1));
            SettingsStore.Save();
            if (same)
            {
                unchanged = true;
                Catalog.Account = data.Account ?? Catalog.Account;
                // Saved by an older Dingus: save the quicker copy now (in the background).
                if (!File.Exists(Path.ChangeExtension(file, ".bin")))
                    _ = Task.Run(() => { try { WriteCatalog(file, data); } catch (Exception ex) { Log.Error(ex); } });
                AccountChanged?.Invoke();
                Message?.Invoke($"Playlist up to date · {Catalog.Channels.Count:N0} channels · {Catalog.Movies.Count:N0} films · {Catalog.Series.Count:N0} shows{BackupNote(p)}{KeptNote}");
            }
            else
            {
                await Task.Run(() => Time("playlist: saving a copy", () => WriteCatalog(file, data)));
                if (gen != _gen) return; // (another playlist chosen meanwhile)
                RemoveDividers(data); // (on screen only: the saved copy keeps them, so the switch can bring them back)
                MergeCategories(data);
                Catalog = data;
                _catalogFor = p.Id;
                Raise(CatalogChanged, "new playlist");
                Memory.CompactSoon();
                Message?.Invoke($"Playlist updated · {data.Channels.Count:N0} channels · {data.Movies.Count:N0} films · {data.Series.Count:N0} shows{BackupNote(p)}{KeptNote}");
            }
            ok = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Error(ex);
            _refreshFailed = true;
            // (Back to the server in use: this may have been left on the last backup tried.)
            if (gen == _gen && p.Type == PlaylistType.Xtream) Xtream = new XtreamClient(p);
            if (S.VpnOn && (Failover.IsDown(ex) || Failover.Refused(ex)))
            {
                // Most likely the VPN location is blocked: find one that works – the playlist updates by itself then.
                Vpn.Blocked();
                Message?.Invoke($"Couldn't update through {Vpn.Current?.Name ?? "the VPN"}  ·  " +
                    (S.VpnAutoFind ? "looking for a location that works – it updates by itself then" : "try another location in Settings → VPN"));
            }
            else Message?.Invoke("Refresh failed: " + Http.Friendly(ex));
        }
        finally { SetBusy(false, null); }
        if (ok) _refreshFailed = false;

        if (!ok || gen != _gen) return;
        bool guideDue = includeGuide || !File.Exists(EpgFile(p)) ||
                        DateTime.UtcNow - p.LastEpgRefreshUtc > TimeSpan.FromHours(S.EpgRefreshHours);
        if (guideDue) await RefreshEpgAsync();
        else if (!unchanged) await ReloadEpgAsync(); // re-match the saved guide to the updated channel list
    }

    /// <summary>
    /// Full refresh: everything for the playlist in use – channels, films, shows and the TV guide – downloaded again
    /// from the main server first. Nothing saved is thrown away until the new copy has arrived, so if the download
    /// fails (offline, server down) you keep what you had. Continue watching and My List are kept either way.
    /// </summary>
    public async Task FullRefreshAsync()
    {
        var p = Active;
        if (p == null) return;
        while (IsBusy) await Task.Delay(100); // (an update already running finishes first)
        p.ActiveServerIndex = 0; // the main server first again
        SettingsStore.Save();
        _acceptEmpty = true; // (you asked for everything afresh: a section the provider now says is empty is emptied)
        try { await RefreshAsync(includeGuide: true); } // replaces the saved copies only when the new ones arrive
        finally { _acceptEmpty = false; }
        if (_refreshFailed) Message?.Invoke("Full refresh didn't finish – you still have everything from before. Try again in a moment.");
    }

    bool _refreshFailed;

    /// <summary>The VPN moved to a location that works: an update that failed through the old one is tried again.</summary>
    void OnVpnSwitched()
    {
        if (!_refreshFailed) return;
        _vpnRetry.Stop();
        _vpnRetry.Start(); // (on the UI thread, a moment after the switch)
    }

    static readonly System.Text.RegularExpressions.Regex DividerRx = new(@"#{3,}|={3,}|\*{3,}|~{3,}|▬{2,}|━{2,}|—{3,}|-{5,}|_{4,}|•{3,}|★{3,}",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>"##### Locals #####", "===== SPORT =====" or a name with no letters or numbers: a divider, not a channel.</summary>
    public static bool IsDivider(string name) => string.IsNullOrWhiteSpace(name) || DividerRx.IsMatch(name) || !name.Any(char.IsLetterOrDigit);

    /// <summary>
    /// Leaves out the divider "channels" some providers put between groups – anywhere in a category, as on the Fire TV
    /// (Settings → Remove divider channels).
    /// </summary>
    static void RemoveDividers(CatalogData d)
    {
        if (!SettingsStore.Current.RemoveDividers) return;
        int n = d.Channels.RemoveAll(c => IsDivider(c.Name));
        if (n > 0) Log.Info($"Left out {n} divider channel(s)");
    }

    static readonly System.Text.RegularExpressions.Regex CatQualityRx = new(
        @"\b(?:hevc|h\.?265|x265|fhd|uhd|4k|hd|sd|50\s*fps|60\s*fps|raw|backup|b/u)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    static readonly System.Text.RegularExpressions.Regex CatSpaceRx = new(@"[\s\-–:|/]+", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>"UK| GENERAL HEVC" → "uk general": categories that differ only by quality are the same category.</summary>
    public static string CategoryKey(string name) => CatSpaceRx.Replace(CatQualityRx.Replace(name ?? "", " ").ToLowerInvariant(), " ").Trim();

    /// <summary>
    /// Settings → Merge matching categories (Live TV): "UK| GENERAL" and "UK| GENERAL HEVC" become one category with the
    /// first one's name and place, in its own order, each channel from the others beside the channel it matches
    /// ("Comedy Central FHD" next to "Comedy Central HEVC FHD"), so merged channels get both as sources; ones that match
    /// nothing go at the end. On screen only – the saved playlist keeps them apart, so the switch can undo it.
    /// </summary>
    static void MergeCategories(CatalogData d)
    {
        _mergedMembers = new();
        _manualStats = new();
        _rawLive = d.LiveCategories;
        _rawByCat = null;
        bool auto = SettingsStore.Current.MergeCategories;
        var manual = Instance.Active?.CategoryMerges;
        if (d.LiveCategories.Count < 2 || (!auto && (manual == null || manual.Count == 0))) return;
        // Only categories treated the same are merged: a hidden or parental-locked one is never merged with one you can
        // see (its channels would show), nor the other way round. (One you've merged yourself goes with the category
        // you put it into – but never a locked one into an unlocked one, or the other way round.)
        var hidden = Instance.HiddenSet("live", includeLocked: false);
        var locked = Parental.LockedSet("live");
        var ids = new HashSet<string>(d.LiveCategories.Select(c => c.Id));
        var groups = new List<List<Category>>();
        var byKey = new Dictionary<string, List<Category>>();
        var groupOf = new Dictionary<string, List<Category>>();
        var mine = new List<(Category c, string into)>();
        foreach (var c in d.LiveCategories)
        {
            var into = ManualTarget(manual, ids, c.Id);
            if (into != null && locked.Contains(c.Id) == locked.Contains(into)) { mine.Add((c, into)); continue; }
            string k;
            if (auto)
            {
                k = CategoryKey(c.Name);
                // A name that's little more than a quality word ("UK| HD", "UK| SD", "4K") stays a category of its own.
                if (k.Replace(" ", "").Length < 4) k = "\0" + c.Id;
            }
            else k = "\0" + c.Id;
            if (hidden.Contains(c.Id)) k += "\0hidden";
            if (locked.Contains(c.Id)) k += "\0locked";
            if (!byKey.TryGetValue(k, out var g)) { byKey[k] = g = new List<Category>(1); groups.Add(g); }
            g.Add(c);
            groupOf.TryAdd(c.Id, g);
        }
        // Yours go in last, after the category they're merged into (and any it was merged with).
        var mineIds = new HashSet<string>();
        foreach (var (c, into) in mine)
        {
            if (groupOf.TryGetValue(into, out var g)) { g.Add(c); mineIds.Add(c.Id); }
            else { var own = new List<Category> { c }; groups.Add(own); groupOf.TryAdd(c.Id, own); } // (can't happen: kept as it was)
        }
        if (groups.Count == d.LiveCategories.Count) return;

        var byCat = d.Channels.GroupBy(c => c.CategoryId ?? "").ToDictionary(g => g.Key, g => g.ToList());
        _rawByCat = byCat;
        var placed = new HashSet<Channel>();
        var channels = new List<Channel>(d.Channels.Count);
        foreach (var g in groups)
        {
            var first = g[0];
            // Each channel joins the first with the same name, wherever that is, so every version sits together; the
            // first category's order decides where each lot goes.
            var lots = new List<List<Channel>>();
            var lotOf = new Dictionary<string, List<Channel>>();
            foreach (var cat in g)
            {
                bool yours = mineIds.Contains(cat.Id);
                int joined = 0, added = 0;
                foreach (var ch in byCat.GetValueOrDefault(cat.Id) ?? new List<Channel>())
                {
                    var key = g.Count > 1 ? ChannelMerger.Key(ch) : null;
                    if (string.IsNullOrEmpty(key) || !lotOf.TryGetValue(key, out var lot))
                    {
                        lot = new List<Channel>(2);
                        lots.Add(lot);
                        if (!string.IsNullOrEmpty(key)) lotOf[key] = lot;
                        added++;
                    }
                    else joined++;
                    lot.Add(ch);
                }
                if (yours) _manualStats[cat.Id] = (joined, added);
            }
            foreach (var ch in lots.SelectMany(l => l))
            {
                ch.CategoryId = first.Id;
                channels.Add(ch);
                placed.Add(ch);
            }
        }
        channels.AddRange(d.Channels.Where(c => !placed.Contains(c))); // (channels in no listed category, as they were)
        int merged = d.LiveCategories.Count - groups.Count;
        d.Channels = channels;
        d.LiveCategories = groups.Select(g => g[0]).ToList();
        _mergedMembers = groups.Where(g => g.Count > 1).ToDictionary(g => g[0].Id, g => g.Select(c => c.Id).ToList());
        Log.Info($"Merged {merged} matching categor{(merged == 1 ? "y" : "ies")}");
    }

    /// <summary>Whether the playlist in use has backup server addresses.</summary>
    public bool HasBackups => Failover.HasBackups(Active);

    static string BackupNote(PlaylistConfig p) => Failover.Status(p) is { } s ? " · " + s : "";

    /// <summary>A stream won't start: the server may be down. Moves to the first backup address that answers; true if it moved.</summary>
    public async Task<bool> TryBackupAsync()
    {
        var p = Active;
        if (p == null || !Failover.HasBackups(p)) return false;
        if (!await Failover.RecoverAsync(p, _cts.Token)) return false;
        if (p.Type == PlaylistType.Xtream) Xtream = new XtreamClient(p);
        Message?.Invoke(Failover.Status(p) ?? "");
        return true;
    }

    /// <summary>Whether the playlist's server can be reached (moving to a backup when only that one can).</summary>
    public async Task<bool> ServerAnswersAsync()
    {
        var p = Active;
        if (p == null) return true;
        return await Failover.AnswersAsync(p, _cts.Token) || await TryBackupAsync();
    }

    /// <summary>A saved stream address, with the server swapped for the one in use.</summary>
    public string UseActiveServer(string url) => Failover.Rewrite(Active, url);

    /// <summary>What a refresh couldn't get and kept from before ("films", "TV shows"), or null.</summary>
    string _kept;
    /// <summary>The films or shows didn't arrive in the last refresh (whether or not there were some to keep).</summary>
    bool _partMissing;
    bool _acceptEmpty;
    string KeptNote => _kept == null ? "" : $" · {_kept} couldn't be updated this time, so you still have the ones from before";

    /// <summary>
    /// One list from the provider. When there was one before, an empty or broken answer is a hiccup, not "there are none
    /// now" – it fails, so what you had is kept. (A Full refresh believes a proper empty list.)
    /// </summary>
    internal static async Task<List<T>> ListAsync<T>(Func<Task<List<T>>> get, bool hadSome, bool acceptEmpty)
    {
        List<T> l;
        try { l = await get(); }
        catch (NotAListException) when (!hadSome) { return new(); } // (some providers send nothing at all for a section they don't have)
        if (l.Count == 0 && hadSome && !acceptEmpty) throw new NotAListException();
        return l;
    }

    async Task<CatalogData> FetchXtreamAsync(PlaylistConfig p, CancellationToken ct)
    {
        _kept = null;
        _partMissing = false;
        var had = _catalogFor == p.Id ? Catalog : new CatalogData(); // what's showing now, for anything that doesn't arrive
        bool empty = _acceptEmpty;
        var x = new XtreamClient(p);
        Xtream = x;

        SetBusy(true, "Signing in…");
        var account = await x.LoginAsync(ct);

        SetBusy(true, "Loading channels…");
        // (If the channels don't arrive – or there are suddenly none – the refresh fails and everything stays as it was.)
        List<Category> liveCats;
        List<Channel> live;
        try
        {
            liveCats = await ListAsync(() => x.GetCategoriesAsync("get_live_categories", ct), had.LiveCategories.Count > 0, false);
            live = await ListAsync(() => x.GetLiveStreamsAsync(ct), had.Channels.Count > 0, false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && XtreamClient.Refusal(account) is { } why) { throw new InvalidOperationException(why, ex); }
        if (live.Count == 0 && XtreamClient.Refusal(account) is { } refused) throw new InvalidOperationException(refused);

        List<Category> vodCats = new(), serCats = new();
        List<Movie> movies = new();
        List<Series> series = new();
        try
        {
            SetBusy(true, "Loading films…");
            vodCats = await ListAsync(() => x.GetCategoriesAsync("get_vod_categories", ct), had.VodCategories.Count > 0, empty);
            movies = await ListAsync(() => x.GetMoviesAsync(ct), had.Movies.Count > 0, empty);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Error(ex);
            _partMissing = true;
            vodCats = had.VodCategories; movies = had.Movies;
            if (movies.Count > 0) _kept = "films";
        }
        try
        {
            SetBusy(true, "Loading TV shows…");
            serCats = await ListAsync(() => x.GetCategoriesAsync("get_series_categories", ct), had.SeriesCategories.Count > 0, empty);
            series = await ListAsync(() => x.GetSeriesAsync(ct), had.Series.Count > 0, empty);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Error(ex);
            _partMissing = true;
            serCats = had.SeriesCategories; series = had.Series;
            if (series.Count > 0) _kept = _kept == null ? "TV shows" : "films and TV shows";
        }

        return new CatalogData
        {
            Account = account,
            LiveCategories = liveCats,
            Channels = live,
            VodCategories = vodCats,
            Movies = movies,
            SeriesCategories = serCats,
            Series = series,
        };
    }

    async Task<CatalogData> FetchM3uAsync(PlaylistConfig p, CancellationToken ct)
    {
        var src = Failover.Active(p)?.Trim() ?? "";
        _kept = null;
        _partMissing = false;
        var had = _catalogFor == p.Id ? Catalog : new CatalogData();
        bool hadSome = had.Channels.Count + had.Movies.Count + had.Series.Count > 0;
        CatalogData Read(TextReader r) { var d = M3uParser.Parse(r); M3uParser.KeepIds(d, had); return d; }
        SetBusy(true, "Downloading playlist…");
        if (File.Exists(src))
            return await Task.Run(() => { using var r = new StreamReader(src); return Read(r); }, ct);

        using var resp = await Http.Client.GetAsync(src, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        await using var stream = await Http.BodyAsync(resp, ct);
        SetBusy(true, "Reading playlist…");
        var data = await Task.Run(() => { using var r = new StreamReader(stream); return Read(r); });
        // An error page or an empty answer where there was a playlist before: keep what you had.
        if (hadSome && data.Channels.Count + data.Movies.Count + data.Series.Count == 0) throw new NotAListException();
        return data;
    }

    public async Task RefreshEpgAsync()
    {
        if (IsBusy) return;
        var p = Active;
        if (p == null) return;
        var gen = _gen;
        var ct = _cts.Token;
        var urls = EpgUrlsFor(p);
        if (urls.Count == 0) return;

        IsFirstLoad = false;
        BusyIsGuide = true;
        SetBusy(true, "Downloading TV guide…");
        try
        {
            await EpgService.DownloadAllAsync(urls, EpgFile(p), ct);
            if (gen != _gen) return;
            SetBusy(true, "Matching TV guide…");
            var channels = GuideChannels();
            var shift = S.EpgShiftMinutes;
            var file = EpgFile(p);
            var overrides = new Dictionary<string, string>(p.EpgOverrides);
            var epg = await Task.Run(() => EpgService.LoadOrParse(file, channels, shift, overrides));
            if (gen != _gen) return;
            SetEpg(epg);
            Memory.CompactSoon();
            p.LastEpgRefreshUtc = DateTime.UtcNow;
            SettingsStore.Save();
            Raise(EpgChanged, "new guide");
            Message?.Invoke($"TV guide updated · {epg.MatchedChannels:N0} of {channels.Count:N0} channels matched");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Error(ex);
            Message?.Invoke("TV guide update failed: " + Http.Friendly(ex));
        }
        finally { SetBusy(false, null); }
    }

    /// <summary>
    /// Every guide to use, best first (Settings → TV guide → Guide sources). Channels are matched to the first guide that
    /// has them, so higher sources win and lower ones fill in whatever they lack.
    /// </summary>
    public List<string> EpgUrlsFor(PlaylistConfig p) => GuideSources.Urls(p);

    // ---------------------------------------------------------------- urls & details

    public string StreamUrl(Channel c) =>
        c.Url ?? Xtream?.LiveUrl(c, S.PreferHls);

    public string MovieUrl(Movie m) => m.Url ?? Xtream?.MovieUrl(m);

    DateTime _accountCheckedUtc;

    /// <summary>Re-reads subscription status and connections in use (at most every 5 minutes). Returns true if it changed.</summary>
    public async Task<bool> RefreshAccountAsync()
    {
        if (Xtream == null || IsBusy || DateTime.UtcNow - _accountCheckedUtc < TimeSpan.FromMinutes(5)) return false;
        _accountCheckedUtc = DateTime.UtcNow;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var acc = await Xtream.LoginAsync(cts.Token);
            Catalog.Account = acc;
            return true;
        }
        catch (Exception ex) { Log.Error(ex); return false; }
    }

    /// <summary>
    /// Signs in again straight away (no 5-minute wait) – what checking the subscription by hand does. A stream the
    /// server refused after a network or VPN change often plays once this has been done. True if it signed in.
    /// </summary>
    public async Task<bool> SignInNowAsync()
    {
        if (Xtream == null) return false;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var acc = await Xtream.LoginAsync(cts.Token);
            acc.ServerTimeZone ??= Catalog.Account?.ServerTimeZone;
            Catalog.Account = acc;
            _accountCheckedUtc = DateTime.UtcNow;
            return true;
        }
        catch (Exception ex) { Log.Error(ex); return false; }
    }

    /// <summary>Stores fresh subscription details (e.g. from a connection check) and lets the screens showing them know. Call on the UI thread.</summary>
    public void SetAccount(AccountInfo acc)
    {
        if (acc == null) return;
        acc.ServerTimeZone ??= Catalog.Account?.ServerTimeZone;
        Catalog.Account = acc;
        _accountCheckedUtc = DateTime.UtcNow;
        AccountChanged?.Invoke();
    }

    /// <summary>Rebuilds a playable film/episode from its "Continue watching" entry (null if it's gone from the playlist).</summary>
    /// <summary>The film or show is in a hidden or locked category.</summary>
    public bool IsHiddenEntry(ResumeEntry e)
    {
        var hidden = HiddenSet(e.Kind == "movie" ? "vod" : "series");
        if (hidden.Count == 0) return false; // (nothing's hidden: no need to look through the whole library)
        if (e.Kind == "movie")
        {
            var m = Catalog.Movies.FirstOrDefault(x => x.Id == e.ItemId);
            return m != null && hidden.Contains(m.CategoryId);
        }
        var s = Catalog.Series.FirstOrDefault(x => x.Id == e.SeriesId);
        return s != null && hidden.Contains(s.CategoryId);
    }

    public VodItem ResumeItem(ResumeEntry e)
    {
        if (IsHiddenEntry(e)) return null;
        string url = null;
        if (e.Kind == "movie")
        {
            var m = Catalog.Movies.FirstOrDefault(x => x.Id == e.ItemId);
            if (m != null) url = MovieUrl(m);
        }
        else if (e.Kind == "episode")
        {
            var s = Catalog.Series.FirstOrDefault(x => x.Id == e.SeriesId);
            var ep = s?.Episodes?.FirstOrDefault(x => x.Id == e.ItemId);
            url = ep != null ? EpisodeUrl(ep) : (s != null || Xtream != null ? EpisodeUrl(new Episode { Id = e.ItemId, Ext = e.Ext ?? "mp4" }) : null);
        }
        if (url == null) return null;
        return new VodItem
        {
            Kind = e.Kind, Title = e.Title, Subtitle = e.Subtitle, Url = url, Image = e.Image, Ext = e.Ext,
            ResumeKey = e.Key, ItemId = e.ItemId, SeriesId = e.SeriesId,
        };
    }

    // ---------------------------------------------------------------- catch-up

    /// <summary>Days of catch-up the channel offers (Xtream only). Unknown length = assume 2 days.</summary>
    public static int CatchupDays(Channel c) => c.HasArchive ? (c.ArchiveDays > 0 ? c.ArchiveDays : 2) : 0;

    /// <summary>True when a programme has started and is still inside the channel's catch-up window.</summary>
    public bool CanCatchup(Channel c, Programme p)
    {
        if (Xtream == null || c.Url != null || p == null) return false;
        int days = CatchupDays(c);
        var now = DateTime.Now;
        return days > 0 && p.Start <= now && p.Start >= now.AddDays(-days);
    }

    public string CatchupUrl(Channel c, Programme p)
    {
        if (!CanCatchup(c, p)) return null;
        var realStart = p.Start.AddMinutes(-S.EpgShiftMinutes); // undo the display shift
        var minutes = (int)Math.Ceiling((p.End - p.Start).TotalMinutes) + 2;
        return Xtream.CatchupUrl(c, realStart, minutes, Catalog.Account?.ServerTimeZone);
    }
    public string EpisodeUrl(Episode e) => e.Url ?? Xtream?.EpisodeUrl(e);

    /// <summary>Catch-up from any moment (not just a programme's start), running up to about now.</summary>
    public string CatchupUrlAt(Channel c, DateTime startLocal, int minutes)
    {
        if (Xtream == null || c?.Url != null || !c.HasArchive) return null;
        return Xtream.CatchupUrl(c, startLocal, minutes, Catalog.Account?.ServerTimeZone);
    }

    public async Task<MediaDetails> GetMovieDetailsAsync(Movie m, CancellationToken ct)
    {
        if (Xtream == null || m.Url != null) return new MediaDetails { Title = m.Name, Poster = m.Poster, Year = m.Year };
        var d = await Xtream.GetVodInfoAsync(m.Id, ct);
        d.Year ??= m.Year;
        return d;
    }

    public async Task<MediaDetails> GetSeriesDetailsAsync(Series s, CancellationToken ct)
    {
        if (s.Episodes != null)
            return new MediaDetails { Title = s.Name, Poster = s.Cover, Plot = s.Plot, Genre = s.Genre, Year = s.Year, Episodes = s.Episodes.OrderBy(e => e.Season).ThenBy(e => e.Number).ToList() };
        if (Xtream == null) return new MediaDetails();
        var d = await Xtream.GetSeriesInfoAsync(s.Id, ct);
        d.Plot ??= s.Plot;
        d.Genre ??= s.Genre;
        d.Year ??= s.Year;
        return d;
    }

    // ---------------------------------------------------------------- categories & favourites

    /// <summary>Categories not to show: ones you've hidden, plus locked ones while the parental PIN hasn't been entered.</summary>
    public HashSet<string> HiddenSet(string kind, bool includeLocked = true)
    {
        var prefix = kind + ":";
        var set = new HashSet<string>();
        var p = Active;
        if (p == null) return set;
        foreach (var h in p.HiddenCategories)
            if (h.StartsWith(prefix, StringComparison.Ordinal)) set.Add(h.Substring(prefix.Length));
        if (includeLocked && Parental.Active) set.UnionWith(Parental.LockedSet(kind));
        return set;
    }

    /// <summary>Live TV categories merged into one (Merge matching categories): the one shown → every category in it.</summary>
    static Dictionary<string, List<string>> _mergedMembers = new();

    // ------------------------------------------------------------------ merging a category into another yourself

    /// <summary>The playlist's own Live TV categories, before any merging.</summary>
    static List<Category> _rawLive = new();
    /// <summary>Each of the playlist's Live TV categories' channels, when merging moved them (null: they're where they were).</summary>
    static Dictionary<string, List<Channel>> _rawByCat;
    /// <summary>Your merges: category → (channels that joined one they matched, channels added).</summary>
    static Dictionary<string, (int Joined, int Added)> _manualStats = new();

    /// <summary>
    /// Where a category you've merged ends up – following a merge of the one it went into, too – or null: not merged,
    /// or the category it went into is gone from the playlist, or the merges go round in a circle.
    /// </summary>
    static string ManualTarget(Dictionary<string, string> manual, HashSet<string> ids, string id)
    {
        if (manual == null || !manual.TryGetValue(id, out var t) || !ids.Contains(t)) return null;
        var seen = new HashSet<string> { id };
        while (seen.Add(t))
        {
            if (!manual.TryGetValue(t, out var next) || !ids.Contains(next)) return t;
            t = next;
        }
        return null;
    }

    /// <summary>The playlist's own Live TV categories (before merging), for choosing one to merge.</summary>
    public IReadOnlyList<Category> RawLiveCategories => _rawLive;

    /// <summary>
    /// The Live TV categories as they show (already merged ones once, under their shown name), in your order – what
    /// "Merge a category" offers.
    /// </summary>
    public List<Category> ShownLiveCategories() => CategoryOrder.Apply("live", Catalog.LiveCategories);

    public string LiveCategoryName(string id) =>
        _rawLive.FirstOrDefault(c => c.Id == id)?.Name ?? Catalog.LiveCategories.FirstOrDefault(c => c.Id == id)?.Name;

    public record CategoryMerge(string From, string FromName, string Into, string IntoName, string Note);

    /// <summary>
    /// Your merges, for Settings (ones whose categories are no longer in the playlist say so). Categories that show as one
    /// (Merge matching categories) and went into the same one are one row, under the name they show as; its
    /// <see cref="CategoryMerge.From"/> is each of their ids, one per line.
    /// </summary>
    public List<CategoryMerge> CategoryMerges()
    {
        var p = Active;
        if (p == null) return new();
        bool auto = SettingsStore.Current.MergeCategories;
        var order = new Dictionary<string, int>();
        for (int i = 0; i < _rawLive.Count; i++) order.TryAdd(_rawLive[i].Id, i);
        string GroupKey(string id, string name)
        {
            if (!auto || name == null) return "\0" + id;
            var k = CategoryKey(name);
            return k.Replace(" ", "").Length < 4 ? "\0" + id : k;
        }
        return p.CategoryMerges
            .GroupBy(kv => (kv.Value, GroupKey(kv.Key, LiveCategoryName(kv.Key))))
            .Select(g =>
            {
                var froms = g.Select(kv => kv.Key).OrderBy(id => order.TryGetValue(id, out var o) ? o : int.MaxValue).ToList();
                var from = LiveCategoryName(froms[0]);
                var into = LiveCategoryName(g.Key.Value);
                string note;
                if (from == null || into == null) note = "not in this playlist now";
                else if (froms.Any(id => _manualStats.ContainsKey(id)))
                {
                    int joined = froms.Sum(id => _manualStats.TryGetValue(id, out var st) ? st.Joined : 0);
                    int added = froms.Sum(id => _manualStats.TryGetValue(id, out var st) ? st.Added : 0);
                    note = $"{joined:N0} joined · {added:N0} new";
                }
                else note = "not merged (one's locked)";
                return new CategoryMerge(string.Join("\n", froms), from ?? "Category " + froms[0], g.Key.Value, into ?? "Category " + g.Key.Value, note);
            })
            .OrderBy(m => m.FromName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The categories <paramref name="from"/> can be merged into: any but itself and ones merged into it.</summary>
    public List<Category> MergeTargets(string from)
    {
        var manual = Active?.CategoryMerges;
        var ids = new HashSet<string>(_rawLive.Select(c => c.Id));
        var mine = new HashSet<string>(MembersOf("live", from)); // (and what's already merged with it)
        return ShownLiveCategories().Where(c => c.Id != from && !mine.Contains(c.Id) && ManualTarget(manual, ids, c.Id) != from
                                   && !(manual != null && Reaches(manual, ids, c.Id, from))).ToList();
    }

    /// <summary>Whether following your merges from <paramref name="id"/> passes through <paramref name="to"/>.</summary>
    static bool Reaches(Dictionary<string, string> manual, HashSet<string> ids, string id, string to)
    {
        var seen = new HashSet<string> { id };
        var t = id;
        while (manual.TryGetValue(t, out var next) && ids.Contains(next) && seen.Add(next))
        {
            if (next == to) return true;
            t = next;
        }
        return false;
    }

    /// <summary>What merging would do: channels that match one in <paramref name="into"/>'s category, and new ones.</summary>
    public (int Joined, int Added) PreviewMerge(string from, string into)
    {
        var byCat = _rawByCat ?? Catalog.Channels.GroupBy(c => c.CategoryId ?? "").ToDictionary(g => g.Key, g => g.ToList());
        // (The category as it shows: everything already merged into it.)
        var shownAs = _mergedMembers.FirstOrDefault(kv => kv.Value.Contains(into)).Value ?? new List<string> { into };
        var moving = new HashSet<string>(MembersOf("live", from).Where(id => id != into));
        var keys = new HashSet<string>(shownAs.Where(id => !moving.Contains(id))
            .SelectMany(id => byCat.GetValueOrDefault(id) ?? new List<Channel>())
            .Select(ChannelMerger.Key).Where(k => !string.IsNullOrEmpty(k)));
        int joined = 0, added = 0;
        foreach (var ch in moving.SelectMany(id => byCat.GetValueOrDefault(id) ?? new List<Channel>()))
        {
            var k = ChannelMerger.Key(ch);
            if (!string.IsNullOrEmpty(k) && keys.Contains(k)) joined++; else added++;
        }
        return (joined, added);
    }

    /// <summary>The "Merge a category" window's note on what merging <paramref name="from"/> into <paramref name="into"/> does.</summary>
    public string MergePreviewText(string from, string into)
    {
        if (from == null) return "Choose the category to merge.";
        if (into == null) return "Choose the category to merge it into.";
        var fromName = LiveCategoryName(from) ?? "That category";
        var intoName = LiveCategoryName(into) ?? "that category";
        var locked = Parental.LockedSet("live");
        if (locked.Contains(from) != locked.Contains(into))
            return "One of these is locked (parental controls) and the other isn't, so they can't be merged.";
        var (joined, added) = PreviewMerge(from, into);
        string Ch(int n) => n == 1 ? "1 channel" : $"{n:N0} channels";
        var parts = new List<string>();
        if (joined > 0) parts.Add($"{Ch(joined)} match{(joined == 1 ? "es" : "")} one in {intoName} and become{(joined == 1 ? "s" : "")} extra sources for {(joined == 1 ? "it" : "them")}.");
        if (added > 0) parts.Add($"{(added == 1 ? "1 new one is" : $"{added:N0} new ones are")} added at the end.");
        if (joined == 0 && added == 0) parts.Add($"{fromName} has no channels right now.");
        parts.Add($"{fromName} no longer shows on its own.");
        return string.Join(" ", parts);
    }

    /// <summary>Whether <paramref name="from"/> can go into <paramref name="into"/> (not itself, no circle, both locked or neither).</summary>
    public bool CanMerge(string from, string into) =>
        from != null && into != null && from != into && MergeTargets(from).Any(c => c.Id == into)
        && Parental.LockedSet("live").Contains(from) == Parental.LockedSet("live").Contains(into);

    /// <summary>Merges a Live TV category into another (null: undoes it), then shows the playlist again.</summary>
    public async Task SetCategoryMergeAsync(string from, string into)
    {
        var p = Active;
        if (p == null || string.IsNullOrEmpty(from)) return;
        if (into == null)
            foreach (var id in from.Split('\n')) p.CategoryMerges.Remove(id); // (a row in Your merges can be several)
        else
            // (A category that shows merged with others – matching ones – goes in with all of them. One you merged into it
            // yourself keeps that merge, and follows it: undoing this one then leaves that one as it was.)
            MergeInto(p.CategoryMerges, MembersOf("live", from).ToList(), into, _rawLive.Select(c => c.Id).ToHashSet());
        SettingsStore.Save();
        await LoadActiveAsync(); // (the saved copy again, merged the new way)
    }

    internal static void MergeInto(Dictionary<string, string> merges, IReadOnlyList<string> members, string into, HashSet<string> inPlaylist)
    {
        foreach (var id in members)
        {
            if (id == into) continue;
            if (merges.TryGetValue(id, out var t) && t != into && members.Contains(t) && inPlaylist.Contains(t)) continue; // (its own merge leads here)
            merges[id] = into;
        }
    }

    /// <summary>
    /// The categories behind one on screen: itself, or – for a merged Live TV category – every category merged into
    /// it, so hiding or locking it hides or locks them all (and they stay together next time).
    /// </summary>
    public IEnumerable<string> MembersOf(string kind, string categoryId) =>
        kind == "live" && categoryId != null && _mergedMembers.TryGetValue(categoryId, out var m) ? m : new[] { categoryId };

    public void SetHidden(string kind, string categoryId, bool hidden)
    {
        var p = Active;
        if (p == null) return;
        foreach (var id in MembersOf(kind, categoryId))
        {
            var key = kind + ":" + id;
            p.HiddenCategories.Remove(key);
            if (hidden) p.HiddenCategories.Add(key);
        }
        if (kind == "live") _liveHiddenChanged = true;
        SettingsStore.Save();
        _catDebounce.Stop();
        _catDebounce.Start();
    }

    public void SetHiddenMany(string kind, IEnumerable<string> categoryIds, bool hidden)
    {
        var p = Active;
        if (p == null) return;
        var keys = categoryIds.SelectMany(id => MembersOf(kind, id)).Select(id => kind + ":" + id).ToList();
        var set = new HashSet<string>(p.HiddenCategories);
        foreach (var k in keys) { if (hidden) set.Add(k); else set.Remove(k); }
        p.HiddenCategories = set.ToList();
        if (kind == "live") _liveHiddenChanged = true;
        SettingsStore.Save();
        _catDebounce.Stop();
        _catDebounce.Start();
    }

    /// <summary>Asks every page to rebuild from the current catalogue (e.g. after a display setting changes).</summary>
    public void NotifyCatalogChanged() => Raise(CatalogChanged, "playlist changed");

    public HashSet<string> FavouriteSet() => new(Active?.Favourites ?? new List<string>());

    /// <summary>Adds (as <paramref name="primaryId"/>) or removes (every version) a favourite. Returns the new state.</summary>
    public bool SetFavourite(IEnumerable<string> allIds, string primaryId, bool on)
    {
        var p = Active;
        if (p == null) return false;
        foreach (var id in allIds) p.Favourites.Remove(id);
        if (on) p.Favourites.Add(primaryId);
        SettingsStore.Save();
        return on;
    }

    public bool ToggleFavourite(string channelId)
    {
        var p = Active;
        if (p == null) return false;
        bool on;
        if (p.Favourites.Remove(channelId)) on = false;
        else { p.Favourites.Add(channelId); on = true; }
        SettingsStore.Save();
        return on;
    }

    public void DeletePlaylistData(PlaylistConfig p)
    {
        try { Directory.Delete(AppPaths.PlaylistDir(p.Id), true); } catch { }
    }

    // ---------------------------------------------------------------- cache io

    static CatalogData ReadCatalog(string path)
    {
        try
        {
            var bin = Path.ChangeExtension(path, ".bin");
            if (File.Exists(bin))
            {
                var d = CatalogFile_.Read(bin);
                if (d != null) return d;
            }
            // A copy saved by an older Dingus (JSON) – read it once; the next refresh saves the quick format.
            if (!File.Exists(path)) return null;
            using var fs = File.OpenRead(path);
            return JsonSerializer.Deserialize<CatalogData>(fs, JsonOpts);
        }
        catch (Exception ex) { Log.Error(ex); return null; }
    }

    static void WriteCatalog(string path, CatalogData data)
    {
        var bin = Path.ChangeExtension(path, ".bin");
        var tmp = bin + ".tmp";
        CatalogFile_.Write(tmp, data);
        File.Move(tmp, bin, true);
        try { if (File.Exists(path)) File.Delete(path); } catch { } // the old JSON copy isn't needed any more
        try { File.WriteAllText(path + ".hash", Fingerprint(data)); } catch { }
    }

    /// <summary>True when a fresh download is the same playlist as the saved copy (account details aside).</summary>
    static bool SameAsSaved(string path, CatalogData data)
    {
        try
        {
            var hashFile = path + ".hash";
            return (File.Exists(path) || File.Exists(Path.ChangeExtension(path, ".bin"))) && File.Exists(hashFile)
                   && File.ReadAllText(hashFile) == Fingerprint(data);
        }
        catch { return false; }
    }

    /// <summary>A fingerprint of everything in a playlist except the account details (which change every time).</summary>
    static string Fingerprint(CatalogData data)
    {
        var copy = new CatalogData
        {
            LiveCategories = data.LiveCategories, VodCategories = data.VodCategories, SeriesCategories = data.SeriesCategories,
            Channels = data.Channels, Movies = data.Movies, Series = data.Series, SourceEpgUrl = data.SourceEpgUrl,
        };
        using var h = new HashingStream();
        JsonSerializer.Serialize(h, copy, JsonOpts);
        return h.Hex();
    }

    /// <summary>A write-only stream that just hashes what's written (so nothing big is kept in memory).</summary>
    sealed class HashingStream : Stream
    {
        readonly System.Security.Cryptography.IncrementalHash _h =
            System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        public string Hex() => Convert.ToHexString(_h.GetHashAndReset());
        public override void Write(byte[] buffer, int offset, int count) => _h.AppendData(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => _h.AppendData(buffer);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) { }
        protected override void Dispose(bool disposing) { if (disposing) _h.Dispose(); base.Dispose(disposing); }
    }
}
