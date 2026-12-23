#if LINUX
using Avalonia.Controls;
#else
using System.Windows;
using System.Windows.Controls;
#endif
using Dingus.Models;

namespace Dingus.Services;

/// <summary>Your own order for categories (Live TV, Films, TV Shows), kept per playlist across refreshes.</summary>
public static class CategoryOrder
{
    static Dictionary<string, List<string>> Store => DataService.Instance.Active?.CategoryOrder;

    /// <summary>The categories in your order (ones you haven't moved keep the provider's order, after them).</summary>
    public static List<Category> Apply(string kind, IEnumerable<Category> cats)
    {
        var list = cats.ToList();
        var s = Store;
        if (s == null || !s.TryGetValue(kind, out var ids) || ids.Count == 0) return list;
        var rank = new Dictionary<string, int>();
        for (int i = 0; i < ids.Count; i++) rank.TryAdd(ids[i], i);
        return list.Select((c, i) => (c, k: rank.TryGetValue(c.Id, out var r) ? r : ids.Count + i))
                   .OrderBy(x => x.k).Select(x => x.c).ToList();
    }

    /// <summary>True when you've put this kind's categories in your own order.</summary>
    public static bool HasOrder(string kind) => Store is { } s && s.TryGetValue(kind, out var ids) && ids.Count > 0;

    public const int Top = int.MinValue, Bottom = int.MaxValue;

    /// <summary>Moves a category within the order you see (<paramref name="shown"/>): -1 up, +1 down, Top, Bottom.</summary>
    public static void Move(string kind, IReadOnlyList<string> shown, string id, int delta)
    {
        var s = Store;
        if (s == null) return;
        var data = DataService.Instance.Catalog;
        var cats = kind switch { "vod" => data.VodCategories, "series" => data.SeriesCategories, _ => data.LiveCategories };
        var order = Moved(s.GetValueOrDefault(kind), cats.Select(c => c.Id), shown, id, delta);
        if (order == null) return;
        s[kind] = order;
        SettingsStore.Save();
    }

    /// <summary>
    /// The whole order with <paramref name="id"/> moved past its neighbour among the ones <paramref name="shown"/>. Ones you've
    /// hidden or locked keep their places in between (they used to be sent to the bottom). Null when there's nowhere to go.
    /// </summary>
    internal static List<string> Moved(IEnumerable<string> old, IEnumerable<string> all, IReadOnlyList<string> shown, string id, int delta)
    {
        int i = shown.ToList().IndexOf(id);
        if (i < 0) return null;
        int j = delta == Top ? 0 : delta == Bottom ? shown.Count - 1 : Math.Clamp(i + delta, 0, shown.Count - 1);
        if (i == j) return null;
        var order = (old ?? Array.Empty<string>()).Concat(all).Distinct().ToList();
        if (!shown.All(order.Contains)) order = shown.Concat(order).Distinct().ToList(); // (not known here: as you see them)
        order.Remove(id);
        order.Insert(order.IndexOf(shown[j]) + (j > i ? 1 : 0), id);
        return order;
    }

    /// <summary>
    /// "Reorder" mode's arrows: moves a category one place (<paramref name="delta"/> -1 up, +1 down) and returns the list
    /// in its new order – the fixed ones ("All", "Favourites"…) stay first. Saved straight away.
    /// </summary>
    public static List<Views.CategoryItem> Reordered(string kind, IReadOnlyList<Views.CategoryItem> current, Views.CategoryItem item, int delta)
    {
        var movable = current.Where(c => c.CanMove).ToList();
        Move(kind, movable.Select(c => c.Id).ToList(), item.Id, delta);
        var ids = Store != null && Store.TryGetValue(kind, out var o) ? o : new List<string>();
        var rank = new Dictionary<string, int>();
        for (int i = 0; i < ids.Count; i++) rank.TryAdd(ids[i], i);
        return current.Where(c => !c.CanMove)
            .Concat(movable.Select((c, i) => (c, k: rank.TryGetValue(c.Id, out var r) ? r : ids.Count + i)).OrderBy(x => x.k).Select(x => x.c))
            .ToList();
    }

    public static void Reset(string kind)
    {
        if (Store?.Remove(kind) == true) SettingsStore.Save();
    }

    /// <summary>The right-click menu for a category.</summary>
    public static ContextMenu Menu(string kind, IReadOnlyList<string> shown, string id, Action changed)
    {
        var m = new ContextMenu();
        int i = shown.ToList().IndexOf(id);
        void Add(string text, int delta, bool enabled)
        {
            var mi = new MenuItem { Header = text, IsEnabled = enabled };
            mi.Click += (_, _) => { Move(kind, shown, id, delta); changed(); };
            m.Items.Add(mi);
        }
        Add("Move up", -1, i > 0);
        Add("Move down", 1, i >= 0 && i < shown.Count - 1);
        Add("Move to the top", Top, i > 0);
        Add("Move to the bottom", Bottom, i >= 0 && i < shown.Count - 1);
        m.Items.Add(new Separator());
        var reset = new MenuItem { Header = "Reset to the provider's order", IsEnabled = Store?.ContainsKey(kind) == true };
        reset.Click += (_, _) => { Reset(kind); changed(); };
        m.Items.Add(reset);
        m.Items.Add(new Separator());
        // Hidden categories stay out of the lists, the guide and search; they're ticked back on in Settings → Categories.
        var hide = new MenuItem { Header = "Hide this category" };
        hide.Click += (_, _) =>
        {
            DataService.Instance.SetHidden(kind, id, true);
            MainWindow.Instance?.ShowToast("Category hidden  ·  show it again in Settings → Categories");
        };
        m.Items.Add(hide);
        if (kind == "live")
        {
            // Put this category's channels into another one (matching channels become one with extra sources).
            var merge = new MenuItem { Header = "Merge into…" };
            merge.Click += (_, _) => Views.MergeCategoryWindow.Open(null, id);
            m.Items.Add(merge);
        }
        return m;
    }
}
