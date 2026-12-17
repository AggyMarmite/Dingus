using Dingus.Models;
using Dingus.Views;

namespace Dingus.Services;

/// <summary>
/// Settings → TV guide → Guide sources: the guide addresses in priority order, with the provider's own guide as one of
/// them (movable, or switched off). Kept in the playlist's EpgUrl, one per line, "@provider" marking the provider's
/// place. Shared by Windows and Linux.
/// </summary>
public static class GuideSources
{
    public const string Provider = "@provider";

    /// <summary>The list as stored, the provider's place included (last if it was never moved).</summary>
    public static List<string> Raw(PlaylistConfig p)
    {
        var l = EpgService.SplitUrls(p.EpgUrl).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (!l.Contains(Provider)) l.Add(Provider);
        return l;
    }

    static void Save(PlaylistConfig p, List<string> l)
    {
        // The provider's place is only kept when it isn't simply last (so older lists read the same).
        var keep = l.Count > 0 && l[^1] == Provider ? l.Take(l.Count - 1) : l;
        p.EpgUrl = string.Join("\n", keep);
        SettingsStore.Save();
    }

    /// <summary>The provider's own guide address(es): its xmltv.php, or what the M3U playlist names.</summary>
    public static List<string> ProviderUrls(PlaylistConfig p) =>
        p.Type == PlaylistType.Xtream ? new List<string> { new XtreamClient(p).EpgUrl } : EpgService.SplitUrls(DataService.Instance.Catalog.SourceEpgUrl);

    /// <summary>Every guide to download, best first.</summary>
    public static List<string> Urls(PlaylistConfig p)
    {
        var list = new List<string>();
        foreach (var e in Raw(p))
            foreach (var u in e == Provider ? (p.UseProviderGuide ? ProviderUrls(p) : new List<string>()) : new List<string> { e })
                if (!list.Contains(u, StringComparer.OrdinalIgnoreCase)) list.Add(u);
        return list;
    }

    /// <summary>The rows for Settings, with how many channels each gives listings to (after the guide's next update).</summary>
    public static List<GuideSourceItem> Items(PlaylistConfig p)
    {
        var raw = Raw(p);
        var ds = DataService.Instance;
        var counts = EpgService.CountsBySource(ds.EpgFile(p), ds.Epg);
        var items = new List<GuideSourceItem>();
        for (int i = 0; i < raw.Count; i++)
        {
            bool prov = raw[i] == Provider;
            int? count = null;
            if (prov)
            {
                var pu = ProviderUrls(p).Where(counts.ContainsKey).ToList();
                if (pu.Count > 0) count = pu.Any(u => counts[u] >= 0) ? pu.Sum(u => Math.Max(0, counts[u])) : -1;
            }
            else if (counts.TryGetValue(raw[i], out var c)) count = c;
            items.Add(new GuideSourceItem
            {
                Index = i, Number = (i + 1).ToString(), IsProvider = prov, Url = prov ? "" : raw[i],
                Name = prov ? "Your provider's guide" : Host(raw[i]),
                Detail = prov ? (p.UseProviderGuide ? "Comes with your playlist" : "Off  ·  comes with your playlist") : Masked(raw[i]),
                CountText = !prov || p.UseProviderGuide
                    ? count switch { null => "", -1 => "Couldn't download", var n => $"{n:N0} channel{(n == 1 ? "" : "s")}" }
                    : "",
                Failed = count == -1,
                Enabled = !prov || p.UseProviderGuide,
                CanUp = i > 0, CanDown = i < raw.Count - 1,
            });
        }
        return items;
    }

    static readonly System.Text.RegularExpressions.Regex SecretParam = new(
        @"([?&](?:username|user|password|pass|pwd|token|key|apikey|api_key)=)[^&#]*", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    static readonly System.Text.RegularExpressions.Regex UserInfo = new(@"^([a-z][a-z0-9+.-]*://)[^/@]+@", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>An address as shown on screen: any username, password or key in it replaced by dots (the real one is kept).</summary>
    public static string Masked(string u) => SecretParam.Replace(UserInfo.Replace(u ?? "", "$1•••@"), "$1•••");

    static string Host(string u) => Uri.TryCreate(u, UriKind.Absolute, out var x) && !string.IsNullOrEmpty(x.Host) ? x.Host : Path.GetFileName(u);

    public static void Move(PlaylistConfig p, int from, int to)
    {
        var l = Raw(p);
        if (from < 0 || from >= l.Count || to < 0 || to >= l.Count || from == to) return;
        var x = l[from];
        l.RemoveAt(from);
        l.Insert(to, x);
        Save(p, l);
    }

    /// <summary>Adds an address (above the provider's guide when that's last, so yours comes first). False if it's not one.</summary>
    public static bool Add(PlaylistConfig p, string url)
    {
        url = (url ?? "").Trim();
        if (!Valid(url)) return false;
        var l = Raw(p);
        if (l.Contains(url, StringComparer.OrdinalIgnoreCase)) return true;
        int at = l.IndexOf(Provider);
        l.Insert(at == l.Count - 1 ? at : l.Count, url);
        Save(p, l);
        return true;
    }

    public static bool Edit(PlaylistConfig p, int index, string url)
    {
        url = (url ?? "").Trim();
        var l = Raw(p);
        if (index < 0 || index >= l.Count || l[index] == Provider) return false;
        if (url.Length == 0) { l.RemoveAt(index); Save(p, l); return true; }
        if (!Valid(url)) return false;
        l[index] = url;
        Save(p, l);
        return true;
    }

    public static void Remove(PlaylistConfig p, int index)
    {
        var l = Raw(p);
        if (index < 0 || index >= l.Count || l[index] == Provider) return;
        l.RemoveAt(index);
        Save(p, l);
    }

    public static void SetProvider(PlaylistConfig p, bool on)
    {
        p.UseProviderGuide = on;
        SettingsStore.Save();
    }

    /// <summary>The first address you added (the playlist window's "TV guide address" box), or "".</summary>
    public static string First(PlaylistConfig p) => Raw(p).FirstOrDefault(x => x != Provider) ?? "";

    /// <summary>The playlist window's box: replaces your first address (or adds it first, or removes it when emptied).</summary>
    public static void SetFirst(PlaylistConfig p, string url)
    {
        url = (url ?? "").Trim();
        var l = EpgService.SplitUrls(p.EpgUrl).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        int i = l.FindIndex(x => x != Provider);
        if (i >= 0) { if (url.Length == 0) l.RemoveAt(i); else l[i] = url; }
        else if (url.Length > 0) l.Insert(0, url);
        p.EpgUrl = string.Join("\n", l);
    }

    static bool Valid(string u) =>
        Uri.TryCreate(u, UriKind.Absolute, out var x) && (x.Scheme is "http" or "https" || x.IsFile);
}
