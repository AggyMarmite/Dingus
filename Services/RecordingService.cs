using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
#if LINUX
using Avalonia.Threading;
#else
using System.Windows.Threading;
#endif
using Dingus.Models;

namespace Dingus.Services;

public enum RecordingStatus { Scheduled, Recording, Done, Partial, Failed, Missed, Cancelled }

/// <summary>A programme (or time slot) to record, being recorded, or recorded.</summary>
public class Recording
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string PlaylistId { get; set; }
    public string ChannelId { get; set; }
    public string ChannelName { get; set; }
    public string Title { get; set; }
    /// <summary>The programme's own times (local).</summary>
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    /// <summary>Minutes added before / after, in case the programme starts early or overruns.</summary>
    public int PadBefore { get; set; }
    public int PadAfter { get; set; }
    public RecordingStatus Status { get; set; }
    public string FilePath { get; set; }
    public long Bytes { get; set; }
    public string Error { get; set; }
    /// <summary>The file's timeline has been checked (and repaired if it jumped). Recordings made since 0.9.2 are fixed as they record.</summary>
    public bool TimelineChecked { get; set; }

    /// <summary>When something last arrived, and how long nothing did while it was meant to be recording.</summary>
    [JsonIgnore] public DateTime LastDataUtc { get; set; }
    [JsonIgnore] public TimeSpan Lost { get; set; }

    [JsonIgnore] public DateTime RecordFrom => Start.AddMinutes(-PadBefore);
    [JsonIgnore] public DateTime RecordUntil => End.AddMinutes(PadAfter);
    [JsonIgnore] public bool IsActive => Status == RecordingStatus.Recording;
    [JsonIgnore] public bool IsUpcoming => Status == RecordingStatus.Scheduled;
    [JsonIgnore] public bool IsFinished => Status is RecordingStatus.Done or RecordingStatus.Partial;
}

/// <summary>
/// Records live channels to files (MPEG-TS, playable in Dingus, VLC and most players). Each recording is a
/// separate connection to the provider, written straight to disk through a small buffer – memory stays flat.
/// Dingus has to be open (minimised is fine) for scheduled recordings to happen; the PC is kept awake while one runs.
/// </summary>
public static class RecordingService
{
    static List<Recording> _items = new();
    static readonly Dictionary<string, CancellationTokenSource> Running = new();
    static DispatcherTimer _timer;
    static readonly JsonSerializerOptions Opts = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    static string FilePath => Path.Combine(AppPaths.Root, "recordings.json");
    static readonly HttpClient Client = MakeClient();

    public static event Action Changed;

    public static IReadOnlyList<Recording> All
    {
        get { lock (_items) return _items.ToList(); }
    }

    public static int ActiveCount { get { lock (_items) return _items.Count(r => r.IsActive); } }

    /// <summary>Where recordings go (a folder on this PC, another drive, or a network share such as \\NAS\Recordings).</summary>
    public static string Folder
    {
        get
        {
            var f = SettingsStore.Current.RecordingsFolder;
            return string.IsNullOrWhiteSpace(f)
                ? Path.Combine(AppPaths.Videos, "Dingus Recordings")
                : f;
        }
    }

    static HttpClient MakeClient()
    {
        var h = new SocketsHttpHandler { AllowAutoRedirect = true, ConnectTimeout = TimeSpan.FromSeconds(15), AutomaticDecompression = DecompressionMethods.None };
        var c = new HttpClient(h) { Timeout = Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("VLC/3.0.21 LibVLC/3.0.21");
        return c;
    }

    // ------------------------------------------------------------------ start-up & schedule

    public static void Start()
    {
        _items = JsonFile.Read<List<Recording>>(FilePath, Opts).Value ?? new();

        // Dingus was closed (or crashed) while recording: keep what was saved.
        foreach (var r in _items.Where(r => r.IsActive))
        {
            r.Status = File.Exists(r.FilePath) && new FileInfo(r.FilePath).Length > 0 ? RecordingStatus.Partial : RecordingStatus.Failed;
            r.Error ??= "Dingus was closed during the recording.";
        }
        Save();
        _ = RepairOldRecordingsAsync();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        Tick();
    }

    public static Recording Schedule(string channelId, string channelName, string title, DateTime start, DateTime end)
    {
        var s = SettingsStore.Current;
        var r = new Recording
        {
            PlaylistId = DataService.Instance.Active?.Id,
            ChannelId = channelId, ChannelName = channelName, Title = string.IsNullOrWhiteSpace(title) ? channelName : title,
            Start = start, End = end,
            PadBefore = start > DateTime.Now ? s.RecordPadBefore : 0,
            PadAfter = s.RecordPadAfter,
            Status = RecordingStatus.Scheduled,
        };
        lock (_items) _items.Add(r);
        Save();
        Changed?.Invoke();
        Tick(); // starts straight away if it's already on
        return r;
    }

    /// <summary>Of the playlist in use (another's channel with the same number is a different channel).</summary>
    static bool Here(Recording r) => r.PlaylistId == DataService.Instance.Active?.Id;

    /// <summary>"  ·  from Home": the playlist a recording is from, when it isn't the one in use.</summary>
    public static string From(Recording r) =>
        !Here(r) && SettingsStore.Current.Playlists.FirstOrDefault(p => p.Id == r.PlaylistId) is { } p ? $"  ·  from {p.Name}" : "";

    public static bool IsScheduled(string channelId, DateTime start)
    {
        lock (_items) return _items.Any(r => r.ChannelId == channelId && r.Start == start && Here(r) && (r.IsUpcoming || r.IsActive));
    }

    public static Recording Find(string channelId, DateTime start)
    {
        lock (_items) return _items.FirstOrDefault(r => r.ChannelId == channelId && r.Start == start && Here(r) && (r.IsUpcoming || r.IsActive));
    }

    /// <summary>What's recording (or just about to) on the channel at <paramref name="now"/>: a time slot or the hour the
    /// player's Record button sets when there's no guide. A programme that has ended but is still in its extra minutes isn't.</summary>
    public static Recording OnNow(string channelId, DateTime now)
    {
        lock (_items) return _items.FirstOrDefault(r => r.ChannelId == channelId && r.Start <= now && r.End > now && Here(r) && (r.IsUpcoming || r.IsActive));
    }

    /// <summary>Cancels a scheduled recording, or stops one that's running (what's recorded so far is kept).</summary>
    public static void Cancel(Recording r)
    {
        if (r.IsActive)
        {
            lock (Running) if (Running.TryGetValue(r.Id, out var cts)) cts.Cancel();
            r.Error = "Stopped early.";
        }
        else if (r.IsUpcoming)
        {
            r.Status = RecordingStatus.Cancelled;
            lock (_items) _items.Remove(r);
        }
        Save();
        Changed?.Invoke();
    }

    /// <summary>The recordings still to come, for a backup.</summary>
    internal static string ScheduledJson() => JsonSerializer.Serialize(All.Where(r => r.IsUpcoming).ToList(), Opts);

    /// <summary>From a backup: the ones still to come that aren't here already (what's been recorded here stays as it is).</summary>
    internal static int AddScheduled(string json)
    {
        int n = 0;
        foreach (var r in JsonSerializer.Deserialize<List<Recording>>(json, Opts) ?? new())
            lock (_items)
            {
                if (r == null || !r.IsUpcoming || r.RecordUntil <= DateTime.Now) continue;
                if (_items.Any(x => x.Id == r.Id || x.PlaylistId == r.PlaylistId && x.ChannelId == r.ChannelId && x.Start == r.Start && (x.IsUpcoming || x.IsActive))) continue;
                _items.Add(r);
                n++;
            }
        if (n > 0) { Save(); Changed?.Invoke(); }
        return n;
    }

    /// <summary>Removes a finished recording from the list, and its file if asked.</summary>
    public static void Delete(Recording r, bool deleteFile)
    {
        if (r.IsActive) return;
        if (deleteFile && !string.IsNullOrEmpty(r.FilePath))
        {
            try { if (File.Exists(r.FilePath)) File.Delete(r.FilePath); }
            catch (Exception ex) { Log.Error(ex); }
        }
        lock (_items) _items.Remove(r);
        Save();
        Changed?.Invoke();
    }

    /// <summary>
    /// How many connections would be in use at <paramref name="at"/>: recordings running then, plus one for
    /// watching. Compared with the plan's limit to warn before it's hit.
    /// </summary>
    public static int ConnectionsNeeded(DateTime from, DateTime until, Recording except = null)
    {
        lock (_items)
            return _items.Count(r => r != except && Here(r) && (r.IsUpcoming || r.IsActive) && r.RecordFrom < until && r.RecordUntil > from) + 1;
    }

    public static int MaxConnections => DataService.Instance.Catalog.Account?.MaxConnections ?? 0;

    static void Save()
    {
        try
        {
            List<Recording> copy;
            lock (_items) copy = _items.ToList();
            JsonFile.Write(FilePath, copy, Opts);
        }
        catch (Exception ex) { Log.Error(ex); }
    }

    static void Tick()
    {
        var now = DateTime.Now;
        var activeId = DataService.Instance.Active?.Id;
        List<Recording> due, missed, elsewhere;
        lock (_items)
        {
            due = _items.Where(r => r.IsUpcoming && r.RecordFrom <= now && r.RecordUntil > now && (r.PlaylistId == activeId || OtherXtream(r) != null)).ToList();
            // An M3U playlist that isn't the one in use: its channels aren't known just now, so it says so while there's time to switch.
            elsewhere = _items.Where(r => r.IsUpcoming && r.RecordFrom <= now && r.RecordUntil > now && r.PlaylistId != activeId && OtherXtream(r) == null && r.Error == null).ToList();
            missed = _items.Where(r => r.IsUpcoming && r.RecordUntil <= now).ToList();
        }
        foreach (var r in missed) { r.Status = RecordingStatus.Missed; r.Error ??= "Dingus wasn't open at the time."; }
        foreach (var r in elsewhere)
        {
            var name = SettingsStore.Current.Playlists.FirstOrDefault(p => p.Id == r.PlaylistId)?.Name;
            r.Error = name == null ? "Its playlist isn't in Dingus any more." : $"A different playlist was in use – it's on {name}.";
            if (name != null) MainWindow.Instance?.ShowToast($"{r.Title} can't record: it's on your playlist {name}. Switch to it and it starts.");
        }
        foreach (var r in due) Begin(r);
        if (missed.Count > 0) { Save(); Changed?.Invoke(); }
        KeepAwake.SetRecording(ActiveCount > 0);
    }

    // ------------------------------------------------------------------ recording

    /// <summary>The playlist of a recording that isn't on the one in use, when it can be recorded from there all the same (a login's
    /// channels are addressed by their number, so its list isn't needed).</summary>
    static PlaylistConfig OtherXtream(Recording r)
    {
        var s = SettingsStore.Current;
        return r.PlaylistId == DataService.Instance.Active?.Id ? null
            : s.Playlists.FirstOrDefault(p => p.Id == r.PlaylistId && p.Type == PlaylistType.Xtream && !string.IsNullOrWhiteSpace(r.ChannelId));
    }

    static void Begin(Recording r)
    {
        var ds = DataService.Instance;
        var other = OtherXtream(r);
        // Dingus has only just opened (or the playlist's being swapped): stays scheduled, and starts as soon as the
        // channels are in – it's looked at again every few seconds.
        if (other == null && !ds.CatalogReady) { r.Error = "Your playlist didn't load in time."; return; }
        var ch = other != null ? new Channel { Id = r.ChannelId } : ds.Catalog.Channels.FirstOrDefault(c => c.Id == r.ChannelId);
        var url = ch == null ? null : other != null ? new XtreamClient(other).LiveUrl(ch, SettingsStore.Current.PreferHls) : ds.StreamUrl(ch);
        var playlist = other ?? ds.Active;
        if (url == null)
        {
            r.Status = RecordingStatus.Failed;
            r.Error = "That channel isn't in your playlist any more.";
            Save(); Changed?.Invoke();
            return;
        }
        try
        {
            Directory.CreateDirectory(Folder);
            r.FilePath = UniquePath(Path.Combine(Folder, SafeName($"{r.ChannelName} - {r.Title} - {r.Start:yyyy-MM-dd HHmm}") + ".ts"));
        }
        catch (Exception ex)
        {
            r.Status = RecordingStatus.Failed;
            r.Error = $"Couldn't use the recordings folder ({ex.Message}).";
            Save(); Changed?.Invoke();
            MainWindow.Instance?.ShowToast($"Recording failed: {r.Error}");
            return;
        }
        r.Status = RecordingStatus.Recording;
        r.Error = null;
        var cts = new CancellationTokenSource();
        lock (Running) Running[r.Id] = cts;
        Save();
        Changed?.Invoke();
        MainWindow.Instance?.ShowToast($"Recording {r.Title} on {r.ChannelName}");
#if LINUX
        var dispatcher = Dispatcher.UIThread;
#else
        var dispatcher = Dispatcher.CurrentDispatcher;
#endif
        _ = Task.Run(async () =>
        {
            string error = null;
            try
            {
                await RecordAsync(r, url, cts.Token,
                    async () => await Failover.AnsweringAsync(playlist, url, cts.Token),
                    why => dispatcher.InvokeAsync(() => MainWindow.Instance?.ShowToast($"{r.Title} isn't recording yet: {why} It keeps trying.")));
            }
            catch (Exception ex) { error = ex.Message; Log.Error(ex); }
            await dispatcher.InvokeAsync(() => Finish(r, error, cts.IsCancellationRequested));
        });
    }

    /// <summary>(The self-test tries again sooner.)</summary>
    internal static double RetryScale = 1;

    /// <summary>
    /// Records until its time's up. A connection that drops, however long for, is tried again until then: a router
    /// restarting mustn't cost you the rest of the match.
    /// </summary>
    /// <param name="answering">Asked after a few failures: the address to use, on a backup server if that's the one answering.</param>
    /// <param name="trouble">Told once if nothing at all has been recorded after several tries.</param>
    internal static async Task RecordAsync(Recording r, string url, CancellationToken stop, Func<Task<string>> answering = null, Action<string> trouble = null)
    {
        Exception last = null;
        r.LastDataUtc = DateTime.UtcNow;
        r.Lost = TimeSpan.Zero;
        var buf = new byte[256 * 1024];
        int failures = 0;
        bool hls = false, sawVpn = false;
        // Keeps the time marks running straight through stream restarts and reconnects, so the file's length is right.
        var timeline = new TsTimeline();
        await using var file = new FileStream(r.FilePath, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20);
        while (!stop.IsCancellationRequested && DateTime.Now < r.RecordUntil)
        {
            // Kill switch: nothing is recorded outside the VPN – it carries on as soon as the VPN's back.
            if (Vpn.HoldStreams)
            {
                sawVpn = true;
                try { await Task.Delay(2000, stop); } catch { break; }
                continue;
            }
            long before = r.Bytes;
            try
            {
                using var until = CancellationTokenSource.CreateLinkedTokenSource(stop);
                var left = r.RecordUntil - DateTime.Now;
                if (left <= TimeSpan.Zero) break;
                until.CancelAfter(left);
                DownloadService.MakeRoomToWatch(forRecording: true); // a download steps aside if the plan would have no connection left
                if (!hls && HlsRecorder.LooksLikeHls(null, Uri.TryCreate(url, UriKind.Absolute, out var u) ? u : null)) hls = true;
                if (hls)
                    await HlsRecorder.RunAsync(Client, url, async (data, join) =>
                    {
                        await WritePiece(file, r, timeline, data, join);
                        failures = 0;
                    }, () => Vpn.HoldStreams, until.Token);
                else
                {
                    using var resp = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, until.Token);
                    if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.ServiceUnavailable or (HttpStatusCode)458)
                        throw new IOException("the provider refused the connection – your plan's connection limit may be reached");
                    resp.EnsureSuccessStatusCode();
                    var type = resp.Content.Headers.ContentType?.MediaType;
                    if (HlsRecorder.LooksLikeHls(type, null)) { hls = true; continue; } // (it turned out to be an HLS list)
                    if (type == "text/html") throw new IOException("the provider sent a web page instead of the channel");
                    await using var src = await resp.Content.ReadAsStreamAsync(until.Token);
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(until.Token);

                    timeline.NewConnection();
                    int have = 0;          // bytes in buf not written yet
                    bool synced = false;   // found where packets start
                    bool clocked = false;  // seen this connection's first clock mark
                    while (!Vpn.HoldStreams)
                    {
                        idle.CancelAfter(TimeSpan.FromSeconds(20));
                        if (have == buf.Length)
                        {
                            // No clock mark in the first 256 KB: write what's there as it is.
                            clocked = true;
                        }
                        int n = have == buf.Length ? 0 : await src.ReadAsync(buf.AsMemory(have, buf.Length - have), idle.Token);
                        if (n <= 0 && have < buf.Length) break;
                        have += n;
                        int start = 0;
                        if (!synced)
                        {
                            if (have >= 7 && buf.AsSpan(0, 7).SequenceEqual("#EXTM3U"u8)) { hls = true; have = 0; break; }
                            int sync = TsTimeline.FindSync(buf.AsSpan(0, have));
                            if (sync < 0) { if (have > 4096) { await Write(file, r, buf, 0, have); have = 0; } continue; } // not TS: as is
                            start = sync;
                            synced = true;
                        }
                        if (!clocked)
                        {
                            int at = -1;
                            for (int i = start; i + 188 <= have; i += 188)
                                if (TsTimeline.HasPcr(buf.AsSpan(i, 188))) { at = i; break; }
                            if (at < 0) { Shift(buf, ref have, start); continue; } // keep holding until the clock arrives
                            timeline.Prime(buf.AsSpan(at, 188));
                            clocked = true;
                        }
                        int done = timeline.Process(buf.AsSpan(start, have - start));
                        await Write(file, r, buf, start, done);
                        Shift(buf, ref have, start + done);
                        if (r.Bytes - before > 256 * 1024) failures = 0; // (a few bytes and gone again isn't a working stream)
                    }
                    if (hls) continue;
                    if (synced && have > 0) await Write(file, r, buf, 0, have);
                }
                // It ended by itself: a drop if it had been going, a failure if hardly anything came – so a server that
                // hangs up every time isn't asked again and again without a pause.
                if (!Vpn.HoldStreams && r.Bytes - before <= 256 * 1024) failures = Math.Min(failures + 1, 5);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested || DateTime.Now >= r.RecordUntil) { break; }
            catch (CannotRecordException) { throw; }
            catch (Exception ex) when (Vpn.HoldStreams) { Log.Info("Recording: waiting for the VPN (" + ex.Message + ")"); }
            catch (Exception ex)
            {
                failures++;
                last = ex;
                if (failures <= 6) Log.Error(ex); else Log.Info($"Recording {r.Title}: {ex.Message} (try {failures})");
                if (failures == 6 && r.Bytes == 0) trouble?.Invoke(Http.Friendly(ex) + ".");
                if (failures % 4 == 0 && answering != null)
                    try { url = await answering() ?? url; } catch (Exception e2) { Log.Info("Recording: " + e2.Message); }
            }
            if (!stop.IsCancellationRequested && DateTime.Now < r.RecordUntil)
                try { await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(2 * failures, 0.5, failures > 30 ? 30 : 10) * RetryScale), stop); } catch { break; }
        }
        await file.FlushAsync();
        CountLost(r); // (nothing for the last part, say)
        if (r.Bytes == 0 && last != null && !sawVpn && !stop.IsCancellationRequested) throw last;
        if (sawVpn && r.Bytes == 0 && !stop.IsCancellationRequested) throw new CannotRecordException("the VPN wasn't connected, and streams are set to stop without it.");
        if (timeline.Jumps > 0) Log.Info($"Recording {r.Title}: smoothed {timeline.Jumps} jump(s) in the stream's timeline");
    }

    /// <summary>One piece of an HLS channel (whole packets), its time marks joined on to what's been written.</summary>
    static async Task WritePiece(FileStream file, Recording r, TsTimeline timeline, byte[] data, bool join)
    {
        int start = TsTimeline.FindSync(data);
        if (start < 0) throw new CannotRecordException("this channel's format can't be recorded");
        if (join)
        {
            timeline.NewConnection();
            for (int i = start; i + 188 <= data.Length; i += 188)
                if (TsTimeline.HasPcr(data.AsSpan(i, 188))) { timeline.Prime(data.AsSpan(i, 188)); break; }
        }
        int done = timeline.Process(data.AsSpan(start));
        await Write(file, r, data, start, done);
    }

    static async Task Write(FileStream file, Recording r, byte[] buf, int offset, int count)
    {
        if (count <= 0) return;
        try { await file.WriteAsync(buf.AsMemory(offset, count), CancellationToken.None); }
        catch (Exception ex) { throw new CannotRecordException("it couldn't be saved (" + ex.Message.TrimEnd('.') + ")."); } // (the disk's full or gone: asking the provider again won't help)
        r.Bytes += count;
        CountLost(r);
    }

    static void CountLost(Recording r)
    {
        var now = DateTime.UtcNow;
        if (now - r.LastDataUtc > TimeSpan.FromSeconds(20 * Math.Min(1, RetryScale))) r.Lost += now - r.LastDataUtc;
        r.LastDataUtc = now;
    }

    /// <summary>What to say about parts that didn't arrive: null when it's all there (or nearly).</summary>
    internal static string GapNote(TimeSpan lost) => lost < TimeSpan.FromMinutes(1) ? null
        : $"about {Math.Round(lost.TotalMinutes):0} min is missing, where the connection had dropped.";

    /// <summary>Drops the first <paramref name="from"/> bytes of the buffer (already written or not needed).</summary>
    static void Shift(byte[] buf, ref int have, int from)
    {
        if (from <= 0) return;
        Buffer.BlockCopy(buf, from, buf, 0, have - from);
        have -= from;
    }

    /// <summary>
    /// Recordings made before the timeline fix can show as hours long. Shortly after start-up, each one is checked
    /// once in the background and repaired if needed (one at a time; a recording that's playing is tried next time).
    /// </summary>
    static async Task RepairOldRecordingsAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(20));
        foreach (var r in All.Where(r => r.IsFinished && !r.TimelineChecked))
        {
            try
            {
                if (string.IsNullOrEmpty(r.FilePath) || !File.Exists(r.FilePath)) { r.TimelineChecked = true; continue; }
                int jumps = await RepairAsync(r);
                r.TimelineChecked = true;
                if (jumps > 0) Log.Info($"Repaired the length of recording {r.Title} ({jumps} jump(s) in its timeline)");
            }
            catch (Exception ex) { Log.Error(ex); } // e.g. it's playing – try again next time
        }
        Save();
    }

    /// <summary>Repairs a recording made before the timeline fix (its length showed as hours). Runs in the background.</summary>
    public static async Task<int> RepairAsync(Recording r, IProgress<double> progress = null)
    {
        if (r.IsActive || string.IsNullOrEmpty(r.FilePath) || !File.Exists(r.FilePath)) return -1;
        int jumps = await Task.Run(() => TsTimeline.RepairFileAsync(r.FilePath, progress));
        try { r.Bytes = new FileInfo(r.FilePath).Length; } catch { }
        Save();
        Changed?.Invoke();
        return jumps;
    }

    static void Finish(Recording r, string error, bool stoppedByYou)
    {
        lock (Running) Running.Remove(r.Id);
        long size = 0;
        try { size = File.Exists(r.FilePath) ? new FileInfo(r.FilePath).Length : 0; } catch { }
        r.Bytes = size;
        if (size == 0)
        {
            r.Status = RecordingStatus.Failed;
            r.Error = error ?? (stoppedByYou ? "Stopped before anything was recorded." : "Nothing was received from the provider.");
            try { if (File.Exists(r.FilePath)) File.Delete(r.FilePath); } catch { }
        }
        else if (error != null || (stoppedByYou && DateTime.Now < r.RecordUntil.AddSeconds(-30)))
        {
            r.Status = RecordingStatus.Partial;
            r.Error = error ?? r.Error ?? "Stopped early.";
        }
        else if (GapNote(r.Lost) is { } gap) { r.Status = RecordingStatus.Partial; r.Error = gap; }
        else r.Status = RecordingStatus.Done;
        r.TimelineChecked = true; // smoothed as it recorded
        Save();
        Changed?.Invoke();
        KeepAwake.SetRecording(ActiveCount > 0);
        MainWindow.Instance?.ShowToast(r.Status == RecordingStatus.Done ? $"Recorded: {r.Title}"
            : r.Status == RecordingStatus.Partial && error == null && !stoppedByYou ? $"Recorded: {r.Title} – {r.Error}"
            : r.Status == RecordingStatus.Partial ? $"Recording of {r.Title} ended early – the part recorded is saved."
            : $"Recording of {r.Title} failed: {r.Error}");
    }

    /// <summary>Stops everything (Dingus is closing). What's recorded so far is kept.</summary>
    public static void StopAll()
    {
        lock (Running) foreach (var c in Running.Values) c.Cancel();
        foreach (var r in All.Where(r => r.IsActive)) { r.Status = RecordingStatus.Partial; r.Error = "Dingus was closed during the recording."; }
        Save();
        KeepAwake.SetRecording(false); // (nothing's recording now: the computer may sleep again)
    }

    static string SafeName(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s.Length > 150 ? s[..150] : s;
    }

    static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        for (int i = 2; ; i++)
        {
            var p = Path.Combine(dir, $"{name} ({i}).ts");
            if (!File.Exists(p)) return p;
        }
    }
}
