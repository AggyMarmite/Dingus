using Dingus.Models;

namespace Dingus.Services;

/// <summary>Playing a show's episodes one after another. Shared by both apps.</summary>
public static class Episodes
{
    public static string Code(Episode e) => $"S{e.Season:00}E{e.Number:00}";

    /// <summary>Watch order: seasons ascending, specials (season 0) last, episodes ascending.</summary>
    public static List<Episode> InOrder(IEnumerable<Episode> eps) =>
        eps.OrderBy(e => e.Season == 0 ? int.MaxValue : e.Season).ThenBy(e => e.Number).ToList();

    /// <summary>The player item for an episode, with a link to the one after it (for "Up next"). It keeps the list, so it
    /// carries on working after you leave the page.</summary>
    public static VodItem Item(IReadOnlyList<Episode> list, Series s, int index)
    {
        if (s == null || index < 0 || index >= list.Count) return null;
        var ep = list[index];
        var url = DataService.Instance.EpisodeUrl(ep);
        if (url == null) return null;
        var next = index + 1 < list.Count ? list[index + 1] : null;
        return new VodItem
        {
            Kind = "episode",
            Ext = ep.Ext,
            Title = s.Name,
            Subtitle = $"{Code(ep)}  ·  {ep.Title}",
            Url = url,
            Image = ep.Image ?? s.Cover,
            ResumeKey = "e:" + ep.Id,
            ItemId = ep.Id,
            SeriesId = s.Id,
            Plot = ep.Plot ?? s.Plot,
            Year = s.Year,
            Next = next == null ? null : () => Item(list, s, index + 1),
            NextLabel = next == null ? null : $"{Code(next)}  ·  {next.Title}",
        };
    }

    /// <summary>
    /// An episode started from somewhere that doesn't have the show's list (Continue watching on Home, Downloads): asks
    /// for the list and links the next episode. True when that changed anything. Never throws.
    /// </summary>
    public static async Task<bool> AddNextAsync(VodItem item, bool replace = false)
    {
        if (item is not { Kind: "episode", SeriesId: not null, OtherPlaylist: false } || (item.Next != null && !replace)) return false;
        try
        {
            var ds = DataService.Instance;
            var s = ds.Catalog.Series.FirstOrDefault(x => x.Id == item.SeriesId);
            if (s == null) return false;
            var list = InOrder((await ds.GetSeriesDetailsAsync(s, CancellationToken.None)).Episodes);
            return Link(item, list, s);
        }
        catch (Exception ex) { Log.Error(ex); return false; }
    }

    /// <summary>Gives <paramref name="item"/> what the show's list knows: the next episode, and the description and year.</summary>
    internal static bool Link(VodItem item, List<Episode> list, Series s)
    {
        int at = list.FindIndex(e => e.Id == item.ItemId);
        if (at < 0) return false;
        var full = Item(list, s, at);
        if (full == null) return false;
        item.Next = full.Next;
        item.NextLabel = full.NextLabel;
        item.Plot ??= full.Plot;
        item.Year ??= full.Year;
        return true;
    }
}

/// <summary>
/// Whether a film or episode that "ended" really did. When the connection drops, the player reports the end just the
/// same – which marked it as watched and lost your place.
/// </summary>
public sealed class VodEnd
{
    long _droppedAt = -1;

    /// <summary>A new title started.</summary>
    public void Reset() => _droppedAt = -1;

    /// <summary>
    /// Where it had got to: the last place seen playing, or where you've just skipped to when that's further on (a few quick
    /// skips can reach the end before the clock is looked at again – that isn't being cut off).
    /// </summary>
    public static long Place(long lastSeenMs, long soughtToMs) => Math.Max(lastSeenMs, soughtToMs);

    /// <summary>
    /// True when it stopped well before its end, so it should be opened again from there. Stopping a second time at the
    /// same place means that's simply where the file ends (a copy that was cut short): then it has ended.
    /// </summary>
    public bool Dropped(long atMs, long lengthMs)
    {
        if (lengthMs <= 0 || atMs <= 0 || atMs >= lengthMs * 0.92) return false;
        if (_droppedAt >= 0 && Math.Abs(atMs - _droppedAt) < 15_000) return false;
        _droppedAt = atMs;
        return true;
    }
}
