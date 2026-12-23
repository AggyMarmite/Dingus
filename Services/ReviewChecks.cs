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
            await Check("tidy titles", () => Task.FromResult(TitleNames()));
            await Check("films that stop early", () => Task.FromResult(StopsEarly()));
            await Check("the next episode", () => Task.FromResult(NextEpisode()));
            await Check("team names inside others", () => Task.FromResult(TeamNames()));
            await Check("undoing one merge of several", () => Task.FromResult(Merges()));
            await Check("logins with odd characters", () => Task.FromResult(OddLogins()));
            await Check("names with quotes in an M3U", () => Task.FromResult(QuotedNames()));
            await Check("damaged history file", () => Task.FromResult(DamagedFile(dir)));
            await Check("sport further ahead in the guide", () => Task.Run(() => FarAhead(dir)));
            await Check("pictures that didn't load", () => Pictures());
            await Check("+1 channels and numbered ones", () => Task.FromResult(PlusOnes()));
            await Check("reminders for a team you stop following", () => Task.FromResult(Unfollow()));
            await Check("VPN dropping", Vpn.SelfTestAsync);
            await Check("the VPN key's file", () => Task.FromResult(PrivateFile(dir)));
            await Check("moving a category past hidden ones", () => Task.FromResult(Order()));
            await Check("logins in a backup", () => Task.FromResult(BackupLinks()));
            await Check("an expired subscription", () => Task.FromResult(Expired()));
            await Check("names that only look like backups", () => Task.FromResult(BackupNames()));
            await Check("guide times without seconds", () => Task.FromResult(GuideTimes()));
            await Check("an M3U whose password changed", () => Task.FromResult(SameEntries()));
            await Check("repairing a recording with rubbish in it", () => Rubbish(dir));
#if LINUX
            await Check("starting other programs", () => Task.FromResult(Os.Without("/tmp/a/usr/lib:/tmp/a/usr/lib/vlc:/opt/lib:/tmp/ab", "/tmp/a/") is "/opt/lib:/tmp/ab" ? null : "the AppImage's own folders were left in"));
#endif
            using var web = new Web();
            await Check("a guide that comes back empty", () => EmptyGuide(web, dir));
            await Check("refresh with a part missing", () => Lists(web));
            await Check("download that goes silent", () => Silent(web));
            await Check("recording an HLS channel", () => Hls(web, dir));
            await Check("recording a channel that hangs up", () => HangsUp(web, dir));
            await Check("recording through a long drop", () => LongDrop(web, dir));
            await Check("a download the provider refuses at first", () => Refused(web, dir));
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

    static string TitleNames()
    {
        foreach (var (raw, want) in new[]
                 {
                     ("EN | The Long Journey (2021) 4K", "The Long Journey"), ("Dune: Part Two (2024)", "Dune: Part Two"), ("Thor: Ragnarok", "Thor: Ragnarok"),
                     ("Ant-Man", "Ant-Man"), ("WALL-E", "WALL-E"), ("Non-Stop (2014)", "Non-Stop"), ("NCIS: Los Angeles", "NCIS: Los Angeles"), ("CSI: Miami", "CSI: Miami"),
                     ("NCIS - Los Angeles", "NCIS - Los Angeles"), ("SAS: Rogue Heroes", "SAS: Rogue Heroes"), ("IT: Chapter Two", "IT: Chapter Two"), ("It: Chapter Two (2019)", "It: Chapter Two"),
                     ("EN: Dune: Part Two", "Dune: Part Two"), ("UK - Luther", "Luther"), ("EN - Ant-Man (2015) HD", "Ant-Man"), ("|FR| Amélie", "Amélie"), ("[EN] Heat (1995) [4K]", "Heat"),
                     ("4K | UK | Heat", "Heat"), ("NF - Dark", "Dark"), ("Us (2019)", "Us"), ("HD", "HD"), ("(2012)", "(2012)"), ("The Sub", "The Sub"), ("[REC]", "[REC]"), ("X-Men", "X-Men"),
                 })
            if (Titles.Clean(raw) is var got && got != want) return $"“{raw}” became “{got}”, not “{want}”";
        return null;
    }

    static string StopsEarly()
    {
        var e = new VodEnd();
        const long hour = 3_600_000;
        if (e.Dropped(hour * 95 / 100, hour)) return "the credits counted as cut off";
        if (e.Dropped(0, 0)) return "one of unknown length counted as cut off";
        if (!e.Dropped(hour / 3, hour)) return "stopping a third of the way through counted as the end";
        if (!e.Dropped(hour / 2, hour)) return "a second drop, further on, counted as the end";
        if (e.Dropped(hour / 2 + 2000, hour)) return "a file that ends there would be opened again for ever";
        // Skipping quickly to the end: the last place seen playing is well before it.
        if (new VodEnd().Dropped(VodEnd.Place(hour * 85 / 100, hour - 1000), hour)) return "skipping quickly to the end counted as cut off";
        if (!new VodEnd().Dropped(VodEnd.Place(hour / 2, hour / 3), hour) || VodEnd.Place(hour / 2, -1) != hour / 2) return "an earlier skip changed where it had got to";
        e.Reset();
        return e.Dropped(hour / 2, hour) ? null : "a new title remembered the last one's drops";
    }

    static string NextEpisode()
    {
        var s = new Series { Id = "s1", Name = "A Show", Plot = "About it" };
        Episode E(int season, int n) => new() { Id = $"{season}-{n}", Season = season, Number = n, Title = $"Ep {n}", Url = $"http://x/{season}-{n}" };
        var list = Episodes.InOrder(new[] { E(0, 1), E(2, 1), E(1, 2), E(1, 1) });
        if (string.Join(" ", list.Select(e => e.Id)) != "1-1 1-2 2-1 0-1") return "out of order: " + string.Join(" ", list.Select(e => e.Id));
        var item = new VodItem { Kind = "episode", ItemId = "1-2", SeriesId = "s1" };
        if (!Episodes.Link(item, list, s) || item.Next?.Invoke()?.ItemId != "2-1" || item.Plot != "About it") return "the next one wasn't linked";
        var last = new VodItem { Kind = "episode", ItemId = "0-1", SeriesId = "s1" };
        return Episodes.Link(last, list, s) && last.Next == null ? null : "the last one has a next";
    }

    static string TeamNames()
    {
        foreach (var (team, text, want) in new[]
                 {
                     ("Inter", "Inter Miami v LA Galaxy", false), ("Inter", "Inter v Juventus", true), ("Inter", "Inter Milan v Roma", true), ("Milan", "Inter Milan v Roma", false),
                     ("Milan", "Inter Milan v AC Milan", true), ("AC Milan", "Milan v Roma", true), ("Inter Miami", "Inter Miami v LA Galaxy", true), ("Rangers", "Queens Park Rangers v Hull", false),
                     ("Rangers", "Celtic v Rangers", true), ("Nottingham Forest", "Forest Green Rovers v Barrow", false), ("Man Utd", "Manchester United v Leeds", true), ("Madrid", "Atletico Madrid v Getafe", true),
                 })
            if (Events.Matches(Events.Norm(text), Events.Parse(team)) != want) return $"“{team}” {(want ? "didn't find" : "found")} “{text}”";
        return null;
    }

    static string Merges()
    {
        var all = new HashSet<string> { "a", "a2", "b", "c" };
        var m = new Dictionary<string, string> { ["c"] = "a" };          // C into A
        DataService.MergeInto(m, new[] { "a", "a2", "c" }, "b", all);     // then A (with its match A2) into B
        if (m.GetValueOrDefault("a") != "b" || m.GetValueOrDefault("a2") != "b") return "A didn't go into B";
        m.Remove("a"); m.Remove("a2");                                    // undone
        return m.Count == 1 && m["c"] == "a" ? null : "undoing A → B left C in B";
    }

    static string OddLogins()
    {
        var x = new XtreamClient("http://h:80", "me@home", "p#a/s?s%");
        var url = x.MovieUrl(new Movie { Id = "5", Ext = "mkv" });
        if (url != "http://h/movie/me@home/p%23a%2Fs%3Fs%25/5.mkv" && url != "http://h:80/movie/me@home/p%23a%2Fs%3Fs%25/5.mkv") return url;
        var plain = new XtreamClient("http://h:8080", "user1", "Pa.ss-_!~*'()$&+,;=:9").LiveUrl(new Channel { Id = "7" }, false);
        return plain == "http://h:8080/live/user1/Pa.ss-_!~*'()$&+,;=:9/7.ts" ? null : "an ordinary login was changed: " + plain;
    }

    static string QuotedNames()
    {
        foreach (var (line, want) in new[]
                 {
                     ("#EXTINF:-1 tvg-id=\"a\" group-title=\"Films\",The \"Big\" One", "The \"Big\" One"), ("#EXTINF:-1 group-title=\"A, B\",News, Weather", "News, Weather"),
                     ("#EXTINF:-1,Plain", "Plain"), ("#EXTINF:-1 tvg-name=\"24\" TV\" group-title=\"X\",Shop 24", "Shop 24"),
                 })
        {
            var got = M3uParser.Parse(new StringReader("#EXTM3U\n" + line + "\nhttp://x/1.ts\n")).Channels.FirstOrDefault()?.Name;
            if (got != want) return $"{line} was named “{got}”";
        }
        return null;
    }

    static string DamagedFile(string dir)
    {
        var f = Path.Combine(dir, "history.json");
        var h = new HistoryData();
        h.RecentChannels = new() { "one" };
        JsonFile.Write(f, h);
        h.RecentChannels.Insert(0, "two");
        JsonFile.Write(f, h);
        File.WriteAllText(f, "{\"RecentCh");
        var (back, recovered) = JsonFile.Read<HistoryData>(f);
        if (!recovered || back?.RecentChannels?.Count != 1) return "the copy from the save before wasn't used";
        return JsonFile.Read<HistoryData>(Path.Combine(dir, "none.json")) is { Value: null, Recovered: false } ? null : "a file that isn't there gave something";
    }

    static string FarAhead(string dir)
    {
        var f = Path.Combine(dir, "far.xml");
        string P(double days, string title, string cat)
        {
            var t = DateTime.UtcNow.AddDays(days);
            return $"<programme start=\"{t:yyyyMMddHHmmss} +0000\" stop=\"{t.AddHours(2):yyyyMMddHHmmss} +0000\" channel=\"s.uk\"><title>{title}</title><category>{cat}</category></programme>";
        }
        File.WriteAllText(f, "<?xml version=\"1.0\"?><tv><channel id=\"s.uk\"><display-name>Sport One</display-name></channel>"
            + P(1, "Morning Chat", "Talk") + P(6, "Late Chat", "Talk") + P(6.5, "Rovers v United", "Football") + P(20, "Rovers v City", "Football") + "</tv>");
        var ch = new Channel { Id = "1", Name = "Sport One", EpgId = "s.uk" };
        var epg = EpgService.Parse(f, new List<Channel> { ch }, 0);
        var got = string.Join(", ", (epg.Get("1") ?? new()).Select(p => p.Title));
        return got == "Morning Chat, Rovers v United" ? null : "it kept: " + got;
    }

    static async Task<string> Pictures()
    {
        const string gone = "http://127.0.0.1:1/dingus-selftest.png"; // (nothing answers there: a connection problem)
        if (await ImageFiles.EnsureAsync(gone) != null) return "it found a picture where there isn't one";
        if (!ImageFiles.HasFailed(gone) || !ImageFiles.WorthRetrying(gone)) return "a connection problem was taken as the picture being gone";
        ImageFiles.Failed(gone, lasting: true);
        if (ImageFiles.WorthRetrying(gone)) return "a picture that's gone would be asked for over and over";
        ImageFiles.ForgetFailures();
        if (ImageFiles.HasFailed(gone)) return "it still counted as failed";
        // A server that isn't answering is left alone for a while, and used as normal once it answers.
        for (int i = 1; i <= 3; i++)
        {
            if (ImageFiles.Resting(gone)) return $"its server was left alone after {i - 1} tries";
            await ImageFiles.EnsureAsync(gone + "?" + i);
        }
        if (!ImageFiles.Resting(gone)) return "a server that isn't answering kept being asked";
        if (ImageFiles.Resting("http://127.0.0.1:2/other.png")) return "another server was left alone too";
        if (await ImageFiles.EnsureAsync(gone + "?4") != null || !ImageFiles.WorthRetrying(gone + "?4")) return "a picture skipped meanwhile wouldn't be tried again";
        ImageFiles.Answered(gone, true);
        if (ImageFiles.Resting(gone)) return "it was still left alone after it answered";
        ImageFiles.ForgetFailures();
        return null;
    }

    static string PlusOnes()
    {
        foreach (var (name, want) in new[] { ("ITV2+1", 1), ("ITV2 +1 HD", 1), ("ITV2 + 1", 1), ("Channel Four plus 1", 1), ("E4 +2h", 2), ("UK: Sports+ 1", 0), ("Sports+ 2 HD", 0), ("Sports+", 0) })
            if ((EpgService.TimeshiftOf(name, out var h, out _) ? h : 0) is var got && got != want) return $"“{name}” was taken as {got} hours behind, not {want}";
        return null;
    }

    /// <summary>Only you (and the system) can read it, it can be written again, and what's in it is what was written.</summary>
    static string PrivateFile(string dir)
    {
        var f = Path.Combine(dir, "key.conf");
        for (int go = 1; go <= 2; go++)
        {
#if LINUX
            LinuxVpn.WritePrivately(f, "key " + go);
            if (File.GetUnixFileMode(f) != (UnixFileMode.UserRead | UnixFileMode.UserWrite)) return "others could read it: " + File.GetUnixFileMode(f);
#else
            WindowsVpn.WritePrivately(f, "key " + go);
            var rules = new FileInfo(f).GetAccessControl().GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier));
            var me = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
            foreach (System.Security.AccessControl.FileSystemAccessRule r in rules)
                if (r.IdentityReference.Value is var who && who != me && who != "S-1-5-18" && who != "S-1-5-32-544") return "someone else can open it: " + who;
            if (rules.Count == 0) return "nobody can open it";
#endif
            if (File.ReadAllText(f) != "key " + go) return "it wasn't what was written";
        }
        return null;
    }

    static string Unfollow()
    {
        var p = new Programme { Title = "Testville v Otherton", Start = DateTime.Now.AddDays(1), End = DateTime.Now.AddDays(1).AddHours(2) };
        ReminderService.Toggle("selftest-1", "One", p, new List<string> { "Testville" });
        ReminderService.Toggle("selftest-2", "Two", p, new List<string> { "Testville", "Otherton" });
        ReminderService.Toggle("selftest-3", "Three", p);
        ReminderService.RemoveForTeam("Testville");
        bool one = ReminderService.Has("selftest-1", p.Start), two = ReminderService.Has("selftest-2", p.Start), three = ReminderService.Has("selftest-3", p.Start);
        foreach (var (id, on) in new[] { ("selftest-1", one), ("selftest-2", two), ("selftest-3", three) }) if (on) ReminderService.Toggle(id, "", p);
        return !one && two && three ? null : $"left: only its own {one}, shared with another team {two}, set by hand {three}";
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

    static string Order()
    {
        string M(string old, string id, int delta) => CategoryOrder.Moved(old?.Split(' '), "a h1 b h2 c".Split(' '), new[] { "a", "b", "c" }, id, delta) is { } l ? string.Join(" ", l) : null;
        foreach (var (got, want) in new[]
                 {
                     (M(null, "a", 1), "h1 b a h2 c"), (M(null, "c", -1), "a h1 c b h2"), (M(null, "c", CategoryOrder.Top), "c a h1 b h2"), (M(null, "a", CategoryOrder.Bottom), "h1 b h2 c a"),
                     (M(null, "a", -1), null), (M(null, "x", 1), null),
                 })
            if (got != want) return $"“{got}”, not “{want}”";
        return null;
    }

    static string BackupLinks()
    {
        const string link = "http://tv.example:80/get.php?username=me&password=secret", path = "https://tv.example/playlist/me/secret/m3u", guide = "http://tv.example/xmltv.php?username=me&password=secret", open = "https://guides.example/uk.xml.gz";
        foreach (var (u, whole) in new[] { (link, true), (path, true), (guide, false) })
        {
            var kept = Backup.WithoutLogin(u, whole);
            if (kept.Contains("secret") || kept.Contains("=me") || kept.Contains("/me")) return "a login was left in: " + kept;
            if (Backup.WithLogin(kept, new[] { open, u }, whole) != u) return "restoring on the same PC lost the link: " + kept;
            if (Backup.WithLogin(kept, new[] { open }, whole) != kept) return "another link was put in its place";
        }
        foreach (var u in new[] { open, "@provider", @"C:\tv\guide.xml", "/home/me/guide.xml", "" })
            if (Backup.WithoutLogin(u, wholeLink: false) != u) return "a link with no login was changed: " + u;
        return Backup.WithoutLogin("/home/me/list.m3u", wholeLink: true) == "/home/me/list.m3u" ? null : "a file on this PC was changed";
    }

    static async Task<string> LongDrop(Web web, string dir)
    {
        RecordingService.RetryScale = 0.02;
        try
        {
            string told = null; int asked = 0;
            var r = Rec(dir, "drop", 6);
            web.Refuse = 12; // (more tries than it used to make)
            await RecordingService.RecordAsync(r, web.Base + "/flaky.ts", CancellationToken.None, () => { asked++; return Task.FromResult<string>(null); }, why => told = why);
            if (r.Bytes == 0) return "it gave up before the channel was back";
            if (told == null || asked == 0) return "it didn't say it was having trouble, or look for a backup server";
            if (new FileInfo(r.FilePath).Length != r.Bytes) return "the file isn't as long as it should be";
            r = Rec(dir, "dead", 2);
            web.Refuse = int.MaxValue;
            try { await RecordingService.RecordAsync(r, web.Base + "/flaky.ts", CancellationToken.None); return "a channel that never came was called recorded"; }
            catch (IOException) { }
            if (RecordingService.GapNote(TimeSpan.FromSeconds(30)) != null || RecordingService.GapNote(TimeSpan.FromMinutes(4))?.Contains("4 min") != true) return "a gap isn't described properly";
            return null;
        }
        finally { RecordingService.RetryScale = 1; web.Refuse = 0; }
    }

    static async Task<string> Refused(Web web, string dir)
    {
        var old = SettingsStore.Current.DownloadsFolder;
        DownloadService.RetryScale = 0.01;
        Download d = null;
        try
        {
            SettingsStore.Current.DownloadsFolder = Path.Combine(dir, "refused");
            web.Refuse = 3;
            d = DownloadService.Add(new VodItem { Kind = "movie", Title = "Refused At First", Url = web.Base + "/flaky.ts", ResumeKey = "m:selftest-refused", ItemId = "r", Ext = "ts" }, "selftest-playlist");
            for (int i = 0; i < 100 && d.Status is not (DownloadStatus.Done or DownloadStatus.Failed); i++) await Task.Delay(200);
            return d.Status == DownloadStatus.Done ? null : $"{d.Status}: {d.Error ?? d.WaitReason}";
        }
        finally
        {
            DownloadService.RetryScale = 1; web.Refuse = 0;
            if (d != null) DownloadService.Remove(d);
            SettingsStore.Current.DownloadsFolder = old;
        }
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

    static string Expired()
    {
        var gone = DateTime.UtcNow.AddDays(-3);
        if (XtreamClient.Refusal(new AccountInfo { Status = "Active", ExpiresUtc = DateTime.UtcNow.AddDays(3) }) != null) return "a working account was called expired";
        if (XtreamClient.Refusal(new AccountInfo { Status = "Active" }) != null || XtreamClient.Refusal(null) != null) return "an account with no expiry was called expired";
        if (XtreamClient.Refusal(new AccountInfo { Status = "Active", ExpiresUtc = gone })?.Contains("expired") != true) return "a date that's passed wasn't noticed";
        if (XtreamClient.Refusal(new AccountInfo { Status = "Expired" })?.Contains("expired") != true) return "“Expired” wasn't noticed";
        return XtreamClient.Refusal(new AccountInfo { Status = "Banned" })?.Contains("banned") == true ? null : "“Banned” wasn't noticed";
    }

    static string BackupNames()
    {
        foreach (var n in new[] { "Altitude", "UK: Alternatives", "Altitude 2 HD", "Mirrors", "Sky Sports 1" })
            if (ChannelMerger.IsBackup(new Channel { Name = n })) return $"“{n}” was taken for a backup";
        foreach (var n in new[] { "Sports 1 (Backup)", "Sports 1 backup2", "Sports 1 ALT", "Sports 1 Alt 2", "Sports 1 (2)", "Sports 1 Feed 2", "Sports 1 alternative" })
            if (!ChannelMerger.IsBackup(new Channel { Name = n })) return $"“{n}” wasn't taken for a backup";
        return null;
    }

    static string GuideTimes()
    {
        var full = EpgService.ParseTime("20260102183000 +0100", 0);
        if (full == null) return "an ordinary time wasn't read";
        foreach (var t in new[] { "202601021830 +0100", "20260102183000+0100", "202601021730 +0000" })
            if (EpgService.ParseTime(t, 0) != full) return $"“{t}” was read as {EpgService.ParseTime(t, 0)}";
        return EpgService.ParseTime("20260102", 0) == null ? null : "a date with no time was accepted";
    }

    static string SameEntries()
    {
        CatalogData Read(string server, string pass)
        {
            string L(string tail, string name, string group) => $"#EXTINF:-1 group-title=\"{group}\",{name}\nhttp://{server}/{tail.Replace("$", "me/" + pass)}\n";
            return M3uParser.Parse(new StringReader("#EXTM3U\n" + L("live/$/1.ts", "One", "A") + L("live/$/2.ts", "Two", "A") + L("x/$/index.m3u8", "Same", "A") + L("y/$/index.m3u8", "Same", "A")
                + L("movie/$/3.mkv", "Film", "F") + L("series/$/4.mkv", "Show S01E01", "S")));
        }
        var first = Read("a.example", "old");
        var second = Read("b.example", "new");
        M3uParser.KeepIds(second, first);
        if (second.Channels[0].Id != first.Channels[0].Id || second.Channels[1].Id != first.Channels[1].Id) return "a channel lost its id";
        if (!second.Channels[0].Url.Contains("b.example/live/me/new/")) return "the old address was kept: " + second.Channels[0].Url;
        if (second.Movies[0].Id != first.Movies[0].Id || second.Series[0].Episodes[0].Id != first.Series[0].Episodes[0].Id) return "a film or episode lost its id";
        if (second.Channels[2].Id == first.Channels[2].Id || second.Channels[2].Id == second.Channels[3].Id) return "two alike were mixed up";
        var third = Read("b.example", "new"); // the next refresh: same addresses, still the first ids
        M3uParser.KeepIds(third, second);
        return third.Channels.Select(c => c.Id).SequenceEqual(second.Channels.Select(c => c.Id)) && third.Movies[0].Id == first.Movies[0].Id ? null : "the ids changed at the next refresh";
    }

    static async Task<string> Rubbish(string dir)
    {
        var path = Path.Combine(dir, "rubbish.ts");
        var file = new List<byte>();
        file.AddRange(Web.Piece(1));
        file.AddRange(new byte[5003]);
        for (int n = 100; n < 200; n++) file.AddRange(Web.Piece(n)); // (more than it holds at once)
        await File.WriteAllBytesAsync(path, file.ToArray());
        int jumps = await TsTimeline.RepairFileAsync(path);
        if (jumps != 1) return $"{jumps} jumps found, not 1";
        long now = new FileInfo(path).Length;
        return now == file.Count ? null : $"{file.Count} bytes became {now}";
    }

    static async Task<string> EmptyGuide(Web web, string dir)
    {
        var dest = Path.Combine(dir, "empty-epg.xml");
        await EpgService.DownloadAllAsync(new[] { web.Base + "/guide/a" }, dest, CancellationToken.None);
        if (!EpgService.HasListings(dest)) return "the guide has no listings";
        foreach (var urls in new[] { new[] { web.Base + "/guide/empty" }, new[] { web.Base + "/guide/empty", web.Base + "/guide/empty?2" } })
        {
            try { await EpgService.DownloadAllAsync(urls, dest, CancellationToken.None); return "an empty guide was taken"; }
            catch (InvalidOperationException) { }
            if (!EpgService.HasListings(dest)) return "the listings were lost";
        }
        File.Delete(dest);
        await EpgService.DownloadAllAsync(new[] { web.Base + "/guide/empty" }, dest, CancellationToken.None); // (nothing to keep: as it is)
        return File.Exists(dest) ? null : "a first guide with nothing in it wasn't saved";
    }

    /// <summary>A pretend provider.</summary>
    sealed class Web : IDisposable
    {
        public const int PiecePackets = 50;
        readonly HttpListener _http = new();
        public string Base { get; }
        public volatile string Films = "[]", GuideDown;
        public volatile int GuideRound = 1;
        public int HangUps, Refuse;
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
                else if (path == "/flaky.ts")
                {
                    if (Refuse > 0) { if (Refuse < int.MaxValue) Interlocked.Decrement(ref Refuse); c.Response.StatusCode = 403; c.Response.Close(); return; }
                    body = Piece(1);
                }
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
            if (which == "empty") return "<?xml version=\"1.0\"?><tv><channel id=\"a.uk\"><display-name>A</display-name></channel><!-- nothing on --></tv>";
            string P(string ch, string title) => $"<programme start=\"20300101000000 +0000\" stop=\"20300101010000 +0000\" channel=\"{ch}\"><title>{title}</title></programme>";
            return $"<?xml version=\"1.0\"?><tv><channel id=\"{which}.uk\"><display-name>{which}</display-name></channel><channel id=\"both.uk\"><display-name>Both</display-name></channel>"
                + P(which + ".uk", $"Show {which}{GuideRound}") + P("both.uk", "Shared from " + which) + "</tv>";
        }

        /// <summary>A second of pretend video: whole packets marked with the piece's number, the clock running on.</summary>
        internal static byte[] Piece(int n)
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
