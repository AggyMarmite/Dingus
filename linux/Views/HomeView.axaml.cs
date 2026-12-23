using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dingus.Models;
using Dingus.Services;

namespace Dingus.Views;

/// <summary>
/// Home: a big featured picture at the top (carry on watching, films and episodes you're part-way through,
/// what's on your favourites, new films and shows) that moves on by itself, then rows of channels and titles:
/// favourites, continue watching, coming up next, live sport, reminders, tonight's picks, recently watched, new.
/// Built only while it's on screen, and refreshed every minute so times stay current.
/// </summary>
public partial class HomeView : UserControl, IPage
{
    public string Title => "Home";
    public bool SupportsSearch => false;
    public string SearchHint => "";

    /// <summary>The guide's rows (merged channels, favourites, guide data) are shared with Home.</summary>
    public GuideView Guide { get; set; }
    bool _hooked;
    /// <summary>Kept for the main window; Home doesn't play video in the page any more (Watch opens full screen).</summary>
    public Func<bool> CanPreview { get; set; } = () => false;
    public Control PreviewSlotElement => null;

    bool _shown;
    readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMinutes(1) };
    readonly DispatcherTimer _advance = new() { Interval = TimeSpan.FromSeconds(9) };

    StackPanel FavSection, ResumeSection, MyListSection, NextSection, SportSection, RemindSection, PicksSection, RecentSection, NewFilmsSection, NewShowsSection, TrendFilmsSection, TrendShowsSection, BecauseSection;
    ItemsControl FavList, ResumeList, MyListList, NextList, SportList, RemindList, PicksList, RecentList, NewFilmsList, NewShowsList, TrendFilmsList, TrendShowsList, BecauseList;
    TextBlock PicksHeader, BecauseHeader;
    Border FavEmpty;

    public HomeView()
    {
        InitializeComponent();
        BuildRows();
        _refresh.Tick += (_, _) => Build();
        // The slideshow moves on while someone's around; after a couple of minutes with nobody using the window it rests
        // on its picture, so Dingus left on Home uses next to no processor.
        _advance.Tick += (_, _) => { if (!_heroHover && IsEffectivelyVisible && Memory.SinceActivity < TimeSpan.FromMinutes(2)) Step(+1); };
        // Rebuilt when Live TV has its new channel rows (it works them out in the background after a new playlist).
        AttachedToVisualTree += (_, _) =>
        {
            if (_hooked || Guide == null) return;
            _hooked = true;
            Guide.RowsRebuilt += () => { if (_shown) Dispatcher.UIThread.Post(() => { Build(); BuildTitleRows(); }, DispatcherPriority.Background); };
        };
        DataService.Instance.AccountChanged += () => { if (_shown) UpdateAccount(); };
        DataService.Instance.EpgChanged += () => { if (_shown) Build(); };
        HistoryStore.Changed += () => { if (_shown) Build(); };
        ReminderService.Changed += () => { if (_shown) Build(); };
    }

    public void ApplySearch(string query) { }

    public void OnShown()
    {
        _shown = true;
        Build();
        _refresh.Start();
        _advance.Start();
        RefreshAccount();
        BuildTitleRows();
    }

    int _titleRowsToken;

    /// <summary>Trending films and shows and "Because you watched…", from the film database (each shown when it's ready).</summary>
    DateTime _titleRowsBuiltUtc;
    /// <summary>What the kept rows were made from, and what the ones being made now are (<see cref="TitleRows.Stamp"/>).</summary>
    string _titleRowsStamp, _titleRowsMaking;
    List<WideCard> _keptTrendFilms, _keptTrendShows, _keptBecause;
    string _keptBecauseTitle;

    async void BuildTitleRows()
    {
        if (!_shown) return;
        var stamp = TitleRows.Stamp();
        // Built recently for the same playlist: the same cards (pictures and logos already found) go straight back.
        if (_keptTrendFilms != null && _titleRowsStamp == stamp && DateTime.UtcNow - _titleRowsBuiltUtc < TimeSpan.FromMinutes(30))
        {
            TrendFilmsList.ItemsSource = _keptTrendFilms;
            TrendFilmsSection.IsVisible = _keptTrendFilms.Count > 0;
            TrendShowsList.ItemsSource = _keptTrendShows;
            TrendShowsSection.IsVisible = _keptTrendShows.Count > 0;
            BecauseList.ItemsSource = _keptBecause;
            BecauseHeader.Text = $"Because you watched {_keptBecauseTitle}";
            BecauseSection.IsVisible = _keptBecauseTitle != null && _keptBecause.Count > 0;
            return;
        }
        if (_titleRowsMaking == stamp) return; // (on their way already)
        _titleRowsMaking = stamp;
        int token = ++_titleRowsToken;
        List<WideCard> films = new(), shows = new();
        void Ui(Action a) => Dispatcher.UIThread.Post(a, DispatcherPriority.Background);
        async Task<List<WideCard>> Fill(Task<List<WideCard>> t, ItemsControl list, Control section)
        {
            List<WideCard> cards;
            try { cards = await t; } catch (Exception ex) { Log.Error(ex); return null; }
            if (token != _titleRowsToken || !_shown) return null;
            list.ItemsSource = cards;
            section.IsVisible = cards.Count > 0;
            TitleRows.FillImages(cards, Ui);
            return cards;
        }
        films = await Fill(TitleRows.ChartAsync(Tmdb.Trending, false), TrendFilmsList, TrendFilmsSection);
        shows = await Fill(TitleRows.ChartAsync(Tmdb.Trending, true), TrendShowsList, TrendShowsSection);
        try
        {
            // The film or show you watched most recently.
            var lastFilm = HistoryStore.Recent("movie").FirstOrDefault()?.UpdatedUtc ?? DateTime.MinValue;
            var lastEp = HistoryStore.Recent("episode").FirstOrDefault()?.UpdatedUtc ?? DateTime.MinValue;
            var (title, cards) = await TitleRows.BecauseAsync(lastEp > lastFilm);
            if (title == null && cards.Count == 0) (title, cards) = await TitleRows.BecauseAsync(lastEp <= lastFilm);
            if (token != _titleRowsToken || !_shown) return;
            BecauseList.ItemsSource = cards;
            BecauseHeader.Text = $"Because you watched {title}";
            BecauseSection.IsVisible = title != null && cards.Count > 0;
            TitleRows.FillImages(cards, Ui);
            if (films != null && shows != null && films.Count + shows.Count > 0) // (none: made again next time, not kept)
            {
                _keptTrendFilms = films; _keptTrendShows = shows; _keptBecause = cards; _keptBecauseTitle = title;
                _titleRowsStamp = stamp;
                _titleRowsBuiltUtc = DateTime.UtcNow;
            }
        }
        catch (Exception ex) { Log.Error(ex); }
        finally { if (token == _titleRowsToken) _titleRowsMaking = null; }
    }

    void Wide_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is WideCard c) MainWindow.Instance?.OpenLibraryItem(c.IsMovie, c.Id);
    }

    public void OnHidden()
    {
        _shown = false;
        _titleRowsMaking = null;
        _refresh.Stop();
        _advance.Stop();
        foreach (var list in new ItemsControl[] { NextList, SportList, RemindList, PicksList, ResumeList, MyListList, RecentList, FavList, NewFilmsList, NewShowsList, TrendFilmsList, TrendShowsList, BecauseList })
            list.ItemsSource = null;
        HeroArt.Children.Clear();
        _layer = null;
    }

    public void SetPreviewPlaying(bool playing) { }
    public void TryStartPreview() { }

    async void RefreshAccount()
    {
        if (await DataService.Instance.RefreshAccountAsync() && _shown) UpdateAccount();
    }

    // ------------------------------------------------------------------ building

    void Build()
    {
        if (!_shown || Guide == null) return;
        var ds = DataService.Instance;
        var epg = ds.Epg;
        var now = DateTime.Now;
        UpdateAccount();

        var favs = Guide.FavouriteRows();
        var recent = Guide.RecentlyWatchedRows().Take(20).ToList();
        var all = Guide.RowsIn(GuideView.AllId);

        // Favourites and recently watched: what's on now.
        FavList.ItemsSource = favs.Select(r => NowCard(r, GuideView.FavId, epg, now)).ToList();
        FavEmpty.IsVisible = favs.Count == 0;
        FavSection.IsVisible = !(favs.Count == 0);
        RecentList.ItemsSource = recent.Select(r => NowCard(r, GuideView.RecentId, epg, now)).ToList();
        RecentSection.IsVisible = !(recent.Count == 0);

        // Coming up next: the next programme on your favourites (or recent channels) in the next 3 hours.
        var source = favs.Count > 0 ? favs : recent;
        var listId = favs.Count > 0 ? GuideView.FavId : GuideView.RecentId;
        var next = new List<(DateTime Start, HomeChannelCard Card)>();
        foreach (var r in source)
        {
            var id = Guide.EpgIdOf(r);
            var cur = epg.At(id, now);
            var p = cur != null ? epg.StartingFrom(id, cur.End) : epg.StartingFrom(id, now);
            if (p == null || p.Start - now > TimeSpan.FromHours(3)) continue;
            int mins = (int)Math.Ceiling((p.Start - now).TotalMinutes);
            next.Add((p.Start, new HomeChannelCard
            {
                Row = r, ListId = listId, Title = p.Title,
                When = mins <= 0 ? "Starting now" : mins < 60 ? $"In {mins} min" : $"At {p.Start:HH:mm}",
                Soon = mins <= 15,
                GenreBrush = Genres.Brush(p.Genre),
            }));
        }
        NextList.ItemsSource = next.OrderBy(x => x.Start).Take(20).Select(x => x.Card).ToList();
        NextSection.IsVisible = !(next.Count == 0);

        // Live sport now, across every channel (favourites first).
        var favSet = new HashSet<GuideRow>(favs);
        var sport = new List<(bool Fav, DateTime End, HomeChannelCard Card)>();
        foreach (var r in all)
        {
            var p = epg.At(Guide.EpgIdOf(r), now);
            if (!Genres.IsSport(p, r.Name)) continue;
            sport.Add((favSet.Contains(r), p.End, NowCard(r, GuideView.AllId, epg, now)));
        }
        SportList.ItemsSource = sport.OrderByDescending(x => x.Fav).ThenBy(x => x.End).Take(30).Select(x => x.Card).ToList();
        SportSection.IsVisible = !(sport.Count == 0);

        // Your reminders.
        var reminders = new List<HomeChannelCard>();
        foreach (var rem in ReminderService.Upcoming)
        {
            var r = Guide.RowFor(rem.ChannelId);
            if (r == null) continue;
            bool on = rem.Start <= now;
            reminders.Add(new HomeChannelCard
            {
                Row = r, ListId = GuideView.AllId, Title = rem.Title,
                Upcoming = epg.At(Guide.EpgIdOf(r), rem.Start.AddSeconds(1)) ?? new Programme { Title = rem.Title, Start = rem.Start, End = rem.End },
                When = on ? "On now" : $"{(rem.Start.Date == DateTime.Today ? "Today" : rem.Start.ToString("ddd d MMM"))}  {rem.Start:HH:mm}",
                Soon = !on && rem.Start - now < TimeSpan.FromMinutes(30),
            });
        }
        RemindList.ItemsSource = reminders;
        RemindSection.IsVisible = !(reminders.Count == 0);

        // Tonight's picks: films and sport starting this evening (6pm–midnight, or from now if later).
        var start = DateTime.Today.AddHours(18);
        var end = DateTime.Today.AddDays(1);
        PicksHeader.Text = "Tonight’s picks";
        if (now >= end.AddHours(-1)) { start = DateTime.Today.AddDays(1).AddHours(18); end = start.AddHours(6); PicksHeader.Text = "Tomorrow night’s picks"; }
        else if (now > start) start = now;
        var picks = new List<(bool Fav, DateTime Start, HomeChannelCard Card)>();
        foreach (var r in all)
        {
            var l = epg.Get(Guide.EpgIdOf(r));
            if (l == null) continue;
            for (int i = EpgData.FirstEndingAfter(l, start); i < l.Count && l[i].Start < end; i++)
            {
                var p = l[i];
                if (p.Start < start) continue;
                if (!Genres.IsFilm(p) && !Genres.IsSport(p, r.Name)) continue;
                picks.Add((favSet.Contains(r), p.Start, new HomeChannelCard
                {
                    Row = r, ListId = GuideView.AllId, Title = p.Title, Upcoming = p,
                    When = $"{p.Start:HH:mm}  ·  {(Genres.IsFilm(p) ? "Film" : "Sport")}",
                    GenreBrush = Genres.Brush(p.Genre) ?? Genres.Brush("sport"),
                }));
            }
        }
        PicksList.ItemsSource = picks.OrderByDescending(x => x.Fav).ThenBy(x => x.Start).Take(30).Select(x => x.Card).ToList();
        PicksSection.IsVisible = !(picks.Count == 0);

        // Continue watching: films and episodes you stopped part-way through.
        var resume = HistoryStore.Recent("movie").Concat(HistoryStore.Recent("episode"))
            .OrderByDescending(e => e.UpdatedUtc)
            .Where(e => e.CanResume && !DataService.Instance.IsHiddenEntry(e))
            .Take(20)
            .Select(e => new HomeResumeCard
            {
                Entry = e,
                Subtitle = e.Kind == "episode" && !string.IsNullOrEmpty(e.Subtitle)
                    ? e.Subtitle
                    : e.DurationMs > 0 ? $"{Left(e.DurationMs - e.PositionMs)} left" : "Film",
            })
            .ToList();
        ResumeList.ItemsSource = resume;
        ResumeSection.IsVisible = !(resume.Count == 0);

        // New films and shows from your provider (hidden categories left out).
        var data = ds.Catalog;
        var hiddenVod = ds.HiddenSet("vod");
        var hiddenSeries = ds.HiddenSet("series");
        // Newest 20 without sorting the whole list (it can be 100,000 titles, and Home rebuilds often).
        var newFilms = HomeData.Newest(data.Movies.Where(m => !hiddenVod.Contains(m.CategoryId)), m => m.Added, 20)
            .Select(m => new HomePosterCard { Id = m.Id, IsMovie = true, Title = m.Name, Image = m.Poster, Subtitle = m.Year ?? "Film" }).ToList();
        var newShows = HomeData.Newest(data.Series.Where(x => !hiddenSeries.Contains(x.CategoryId)), x => x.Added, 20)
            .Select(x => new HomePosterCard { Id = x.Id, IsMovie = false, Title = x.Name, Image = x.Cover, Subtitle = x.Year ?? "TV show" }).ToList();
        var myList = HomeData.MyList(data, hiddenVod, hiddenSeries);
        MyListList.ItemsSource = myList;
        MyListSection.IsVisible = myList.Count > 0;
        NewFilmsList.ItemsSource = newFilms;
        NewFilmsSection.IsVisible = !(newFilms.Count == 0);
        NewShowsList.ItemsSource = newShows;
        NewShowsSection.IsVisible = !(newShows.Count == 0);

        BuildHero(epg, now, favs);
    }

    // ------------------------------------------------------------------ featured slides

    sealed class Slide
    {
        public string Key, Label, Title, Meta, Desc, Logo, Poster;
        public double Progress = -1;
        public string PrimaryText, PrimaryIcon, SecondaryText, SecondaryIcon;
        public Action Primary, Secondary;
        /// <summary>Fetches a better picture / description when the slide is first shown.</summary>
        public Func<Task<Extra>> Enrich;
    }
    sealed record Extra(string Art, string Desc, string Meta);
    public sealed class Dot : System.ComponentModel.INotifyPropertyChanged
    {
        public string Title { get; init; }
        bool _on;
        public bool On
        {
            get => _on;
            set { if (_on == value) return; _on = value; PropertyChanged?.Invoke(this, new(nameof(On))); }
        }
        public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
    }

    readonly Dictionary<string, Extra> _extras = new();
    readonly HashSet<string> _enriching = new();
    List<Slide> _slides = new();
    int _index;
    bool _heroHover;
    int _showToken;

    void BuildHero(EpgData epg, DateTime now, List<GuideRow> favs)
    {
        var slides = new List<Slide>();
        var ds = DataService.Instance;

        // 1. Carry on watching: your last channel.
        var last = SettingsStore.Current.LastChannelId;
        var lastRow = last == null ? null : Guide.RowFor(last);
        if (lastRow != null) slides.Add(LiveSlide(lastRow, epg, now, "Carry on watching"));

        // 2. Films and episodes you're part-way through.
        foreach (var e in HistoryStore.Recent("movie").Concat(HistoryStore.Recent("episode"))
                     .OrderByDescending(e => e.UpdatedUtc).Where(e => e.CanResume && !ds.IsHiddenEntry(e)).Take(2))
            slides.Add(ResumeSlide(e));

        // 3. What's on two of your favourites now.
        foreach (var r in favs.Where(r => r != lastRow && epg.At(Guide.EpgIdOf(r), now) != null).Take(2))
            slides.Add(LiveSlide(r, epg, now, "On now · Favourites"));

        // 4. New films and shows.
        var hiddenVod = ds.HiddenSet("vod");
        var hiddenSeries = ds.HiddenSet("series");
        foreach (var m in HomeData.Newest(ds.Catalog.Movies.Where(m => !hiddenVod.Contains(m.CategoryId)), m => m.Added, 2))
            slides.Add(FilmSlide(m));
        foreach (var x in HomeData.Newest(ds.Catalog.Series.Where(x => !hiddenSeries.Contains(x.CategoryId)), x => x.Added, 2))
            slides.Add(ShowSlide(x));

        if (slides.Count == 0) slides.Add(WelcomeSlide(now));
        if (slides.Count > 8) slides = slides.Take(8).ToList();

        bool same = slides.Count == _slides.Count && slides.Zip(_slides).All(t => t.First.Key == t.Second.Key);
        var currentKey = _index < _slides.Count ? _slides[_index].Key : null;
        _slides = slides;
        if (same)
        {
            ApplyText(_slides[_index]); // just refresh the times
            if (_layer == null && _shown) Show(_index, animate: false); // (back on Home: the picture was let go of when you left)
            return;
        }
        int keep = currentKey == null ? -1 : _slides.FindIndex(s => s.Key == currentKey);
        _index = keep >= 0 ? keep : 0;
        Show(_index, animate: false);
    }

    Slide LiveSlide(GuideRow r, EpgData epg, DateTime now, string label)
    {
        var id = Guide.EpgIdOf(r);
        var p = epg.At(id, now);
        var s = new Slide
        {
            Key = "live|" + r.Channel.Id + "|" + (p?.Start.Ticks ?? 0),
            Label = label,
            Title = p?.Title ?? r.DisplayName,
            Logo = r.Logo,
            PrimaryText = "Watch", PrimaryIcon = Icons.Play,
            Primary = () => MainWindow.Instance?.PlayLive(r.Channel, true),
            SecondaryText = "Live TV", SecondaryIcon = Icons.LiveTv,
            Secondary = () => MainWindow.Instance?.ShowInGuide(r, p),
        };
        if (p != null)
        {
            var left = Math.Max(1, (int)Math.Ceiling((p.End - now).TotalMinutes));
            s.Meta = $"{r.DisplayName}  ·  {p.Start:HH:mm} – {p.End:HH:mm}  ·  {left} min left";
            s.Progress = Math.Clamp((now - p.Start).TotalSeconds / Math.Max(1, (p.End - p.Start).TotalSeconds), 0, 1);
            var n = epg.StartingFrom(id, p.End);
            s.Desc = p.Desc ?? (n != null ? $"Next at {n.Start:HH:mm}: {n.Title}" : null);
            s.Enrich = async () => new Extra(await ArtworkService.FindAsync(p), null, null);
        }
        else s.Meta = "No guide information";
        return s;
    }

    Slide ResumeSlide(ResumeEntry e)
    {
        bool movie = e.Kind == "movie";
        var detailsId = movie ? e.ItemId : e.SeriesId;
        var left = e.DurationMs > 0 ? $"{Left(e.DurationMs - e.PositionMs)} left" : null;
        var s = new Slide
        {
            Key = "resume|" + e.Key,
            Label = "Continue watching",
            Title = e.Title,
            Meta = string.Join("  ·  ", new[] { movie ? "Film" : e.Subtitle, left }.Where(x => !string.IsNullOrEmpty(x))),
            Poster = e.Image,
            Progress = e.Fraction,
            PrimaryText = "Resume", PrimaryIcon = Icons.Play,
            Primary = () =>
            {
                var item = DataService.Instance.ResumeItem(e);
                if (item == null) MainWindow.Instance?.ShowToast("That title isn't in your playlist any more.");
                else MainWindow.Instance?.PlayVod(item, resume: true);
            },
        };
        if (!string.IsNullOrEmpty(detailsId))
        {
            s.SecondaryText = "More info"; s.SecondaryIcon = Icons.Info;
            s.Secondary = () => MainWindow.Instance?.OpenLibraryItem(movie, detailsId);
            var cat = DataService.Instance.Catalog;
            if (movie && cat.Movies.FirstOrDefault(m => m.Id == detailsId) is Movie mv) s.Enrich = () => FilmExtra(mv);
            else if (!movie && cat.Series.FirstOrDefault(x => x.Id == detailsId) is Series sr) s.Enrich = () => ShowExtra(sr, false);
        }
        return s;
    }

    Slide FilmSlide(Movie m) => new()
    {
        Key = "film|" + m.Id,
        Label = "New film",
        Title = StripYear(m.Name),
        Meta = MetaLine(null, m.Year, m.Rating),
        Poster = m.Poster,
        PrimaryText = "More info", PrimaryIcon = Icons.Info,
        Primary = () => MainWindow.Instance?.OpenLibraryItem(true, m.Id),
        Enrich = () => FilmExtra(m),
    };

    Slide ShowSlide(Series x) => new()
    {
        Key = "show|" + x.Id,
        Label = "New TV show",
        Title = StripYear(x.Name),
        Meta = MetaLine(x.Genre, x.Year, x.Rating),
        Desc = x.Plot,
        Poster = x.Cover,
        PrimaryText = "More info", PrimaryIcon = Icons.Info,
        Primary = () => MainWindow.Instance?.OpenLibraryItem(false, x.Id),
        Enrich = () => ShowExtra(x, true),
    };

    Slide WelcomeSlide(DateTime now) => new()
    {
        Key = "welcome",
        Label = "Dingus",
        Title = now.Hour < 12 ? "Good morning" : now.Hour < 18 ? "Good afternoon" : "Good evening",
        Meta = DataService.Instance.Active == null ? $"{now:dddd d MMMM}" : $"{DataService.Instance.Active.Name}  ·  {now:dddd d MMMM}",
        Desc = "Pick a channel in Live TV to get started. Your last channel, favourites and new films and shows will show up here.",
        PrimaryText = "Open Live TV", PrimaryIcon = Icons.LiveTv,
        Primary = () => { if (MainWindow.Instance != null) MainWindow.Instance.NavGuide.IsChecked = true; },
    };

    static async Task<Extra> FilmExtra(Movie m)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var d = await DataService.Instance.GetMovieDetailsAsync(m, cts.Token);
        return new Extra(d?.Backdrop, d?.Plot, d == null ? null : MetaLine(d.Genre, d.Year ?? m.Year, ParseRating(d.Rating) ?? m.Rating));
    }

    static async Task<Extra> ShowExtra(Series x, bool meta)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var d = await DataService.Instance.GetSeriesDetailsAsync(x, cts.Token);
        return new Extra(d?.Backdrop, d?.Plot, d == null || !meta ? null : MetaLine(d.Genre ?? x.Genre, d.Year ?? x.Year, ParseRating(d.Rating) ?? x.Rating));
    }

    static double? ParseRating(string r) =>
        double.TryParse(r, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;

    static string MetaLine(string genre, string year, double rating)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(genre)) parts.Add(string.Join(", ", genre.Split(new[] { ',', '/', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(2)));
        if (!string.IsNullOrWhiteSpace(year)) parts.Add(year.Length > 4 ? year[..4] : year);
        if (rating > 0) parts.Add($"★ {rating:0.#}");
        return string.Join("  ·  ", parts);
    }

    static string StripYear(string name) => System.Text.RegularExpressions.Regex.Replace(name ?? "", @"\s*\(\d{4}\)\s*$", "");

    // ------------------------------------------------------------------ rows

    (StackPanel Section, ItemsControl List) Row(string title, string viewAll, string template, out TextBlock header)
    {
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(8, 26, 8, 4) };
        header = new TextBlock { Text = title, Classes = { "rowHeader" } };
        head.Children.Add(header);
        if (viewAll != null)
        {
            var b = new Button { Content = "View all", Classes = { "link" }, Tag = viewAll, VerticalAlignment = VerticalAlignment.Bottom };
            b.Click += ViewAll_Click;
            Grid.SetColumn(b, 1);
            head.Children.Add(b);
        }
        var list = new ItemsControl
        {
            ItemsPanel = (ITemplate<Panel>)Resources["RowPanel"],
            ItemTemplate = (IDataTemplate)Resources[template],
        };
        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = list,
        };
        scroller.AddHandler(PointerWheelChangedEvent, Row_PreviewMouseWheel, RoutingStrategies.Tunnel);
        var section = new StackPanel();
        section.Children.Add(head);
        section.Children.Add(scroller);
        Rows.Children.Add(section);
        return (section, list);
    }

    void BuildRows()
    {
        (FavSection, FavList) = Row("Favourite channels", "fav", "ChannelCard", out _);
        FavEmpty = new Border
        {
            Classes = { "card" }, Margin = new Thickness(8, 4, 8, 0), HorizontalAlignment = HorizontalAlignment.Left, MaxWidth = 560, IsVisible = false,
            Child = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = "No favourites yet", FontWeight = FontWeight.SemiBold },
                    new TextBlock
                    {
                        Text = "In Live TV, right-click a channel (or use the button on its details) and choose “Add / remove favourite”. They'll appear here with what's on now.",
                        Classes = { "muted" }, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0),
                    },
                },
            },
        };
        Rows.Children.Add(FavEmpty);
        (ResumeSection, ResumeList) = Row("Continue watching", null, "ResumeCard", out _);
        (MyListSection, MyListList) = Row("My List", "mylist", "PosterCard", out _);
        MyListSection.IsVisible = false;
        (NextSection, NextList) = Row("Coming up next", null, "ChannelCard", out _);
        (SportSection, SportList) = Row("Live sport now", null, "ChannelCard", out _);
        (RemindSection, RemindList) = Row("Your reminders", null, "ChannelCard", out _);
        (PicksSection, PicksList) = Row("Tonight’s picks", null, "ChannelCard", out PicksHeader);
        (RecentSection, RecentList) = Row("Recently watched", "recent", "ChannelCard", out _);
        (TrendFilmsSection, TrendFilmsList) = Row("Trending films", null, "WideCard", out _);
        (TrendShowsSection, TrendShowsList) = Row("Trending shows", null, "WideCard", out _);
        (BecauseSection, BecauseList) = Row("Because you watched", null, "WideCard", out BecauseHeader);
        foreach (var x in new[] { TrendFilmsSection, TrendShowsSection, BecauseSection }) x.IsVisible = false;
        foreach (var x in new[] { TrendFilmsList, TrendShowsList, BecauseList }) x.Padding = new Thickness(0, 24, 0, 0);
        (NewFilmsSection, NewFilmsList) = Row("New films", "films", "PosterCard", out _);
        (NewShowsSection, NewShowsList) = Row("New TV shows", "shows", "PosterCard", out _);
        PropertyChanged += (_, e) => { if (e.Property == BoundsProperty) Home_SizeChanged(); };
    }

    // ------------------------------------------------------------------ showing a slide

    void Step(int by)
    {
        if (_slides.Count < 2) return;
        _index = (_index + by + _slides.Count) % _slides.Count;
        Show(_index, animate: true);
    }

    async void Show(int index, bool animate)
    {
        var token = ++_showToken;
        var s = _slides[index];
        UpdateDots(index);
        _advance.Stop(); _advance.Start();

        if (!animate)
        {
            ApplyText(s);
            Motion.FadeIn(HeroText, ms: 200);
            _ = ApplyArt(s, token, first: true);
            return;
        }

        // Wait (briefly) for the next picture, so the picture and the words change together – no dip to black.
        var art = ArtUrl(s);
        if (!string.IsNullOrEmpty(art))
        {
            var load = ImageLoader.GetAsync(art, 1600);
            await Task.WhenAny(load, Task.Delay(1200));
            if (token != _showToken) return;
        }
        // The words: a quick fade out, swap, then they drift in. The picture cross-fades underneath.
        _ = ApplyArt(s, token, first: false);
        PreloadNext();
        Motion.FadeOut(HeroText, ms: 180);
        await Task.Delay(190);
        if (token != _showToken) return;
        ApplyText(s);
        Motion.FadeIn(HeroText, fromX: -18, ms: 520);
    }

    /// <summary>Moves the highlight along the dots (rebuilding them only when the slides change).</summary>
    void UpdateDots(int index)
    {
        bool many = _slides.Count > 1;
        HeroDotsBox.IsVisible = many;
        HeroNext.IsVisible = many;
        if (!many) { HeroDots.ItemsSource = null; return; }
        if (HeroDots.ItemsSource is not List<Dot> dots || dots.Count != _slides.Count
            || dots.Where((d, i) => d.Title != _slides[i].Title).Any())
        {
            dots = _slides.Select(x => new Dot { Title = x.Title }).ToList();
            HeroDots.ItemsSource = dots;
        }
        for (int i = 0; i < dots.Count; i++) dots[i].On = i == index;
    }

    void ApplyText(Slide s)
    {
        _extras.TryGetValue(s.Key, out var x);
        HeroLabel.Text = s.Label;
        HeroChip.IsVisible = !string.IsNullOrEmpty(s.Label);
        HeroTitle.Text = s.Title;
        HeroTitle.FontSize = s.Title?.Length > 34 ? 40 : 52;
        HeroTitle.LineHeight = HeroTitle.FontSize * 1.18;
        HeroTitle.MaxHeight = HeroTitle.LineHeight * 2 + 4;
        var meta = !string.IsNullOrEmpty(x?.Meta) ? x.Meta : s.Meta;
        HeroMeta.Text = meta ?? "";
        HeroMeta.IsVisible = !string.IsNullOrEmpty(meta);
        var desc = !string.IsNullOrWhiteSpace(x?.Desc) ? x.Desc : s.Desc;
        HeroDesc.Text = desc?.Trim() ?? "";
        HeroDesc.IsVisible = !string.IsNullOrWhiteSpace(desc);
        HeroProgress.IsVisible = s.Progress >= 0;
        HeroProgress.Value = Math.Max(0, s.Progress);
        HeroPrimaryText.Text = s.PrimaryText;
        HeroPrimaryIcon.Text = s.PrimaryIcon ?? "";
        HeroSecondary.IsVisible = s.Secondary != null;
        HeroSecondaryText.Text = s.SecondaryText ?? "";
        HeroSecondaryIcon.Text = s.SecondaryIcon ?? "";
    }

    string ArtUrl(Slide s) =>
        _extras.TryGetValue(s.Key, out var x) && !string.IsNullOrEmpty(x?.Art) ? x.Art : s.Poster;

    async Task ApplyArt(Slide s, int token, bool first)
    {
        _extras.TryGetValue(s.Key, out var x);
        var url = ArtUrl(s);
        var bmp = string.IsNullOrEmpty(url) ? null : await ImageLoader.GetAsync(url, 1600);
        if (token != _showToken) return;
        CrossFade(bmp, s.Logo, first ? 350 : 900);

        if (x != null || s.Enrich == null || !_enriching.Add(s.Key)) return;
        try { _extras[s.Key] = await s.Enrich() ?? new Extra(null, null, null); }
        catch (Exception ex) { Log.Error(ex); _extras[s.Key] = new Extra(null, null, null); }
        finally { _enriching.Remove(s.Key); }
        if (token != _showToken || !_shown) return;
        var better = _extras[s.Key];
        ApplyText(s);
        if (!string.IsNullOrEmpty(better.Art) && better.Art != url)
        {
            var b2 = await ImageLoader.GetAsync(better.Art, 1600);
            if (b2 == null || token != _showToken) return;
            CrossFade(b2, s.Logo, 900);
        }
    }

    async void PreloadNext()
    {
        if (_slides.Count < 2) return;
        var n = _slides[(_index + 1) % _slides.Count];
        if (_extras.ContainsKey(n.Key) || n.Enrich == null || !_enriching.Add(n.Key)) return;
        try { _extras[n.Key] = await n.Enrich() ?? new Extra(null, null, null); }
        catch (Exception ex) { Log.Error(ex); _extras[n.Key] = new Extra(null, null, null); }
        finally { _enriching.Remove(n.Key); }
        var art = _extras[n.Key].Art ?? n.Poster;
        if (!string.IsNullOrEmpty(art)) _ = ImageLoader.GetAsync(art, 1600);
    }

    // ------------------------------------------------------------------ the picture

    /// <summary>The picture now showing, and its poster / logo (resized with the window).</summary>
    Panel _layer;
    Border _layerPoster;
    Image _layerLogo;

    static readonly IBrush WashBrush = new RadialGradientBrush
    {
        Center = new RelativePoint(0.75, 0.35, RelativeUnit.Relative),
        GradientOrigin = new RelativePoint(0.75, 0.35, RelativeUnit.Relative),
        RadiusX = new RelativeScalar(0.7, RelativeUnit.Relative), RadiusY = new RelativeScalar(0.9, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Color.Parse("#2A3F6E"), 0), new GradientStop(Color.Parse("#141B2B"), 0.6), new GradientStop(Color.Parse("#0A0D13"), 1) },
    };

    /// <summary>Fades a new picture in over the current one (which then goes), with a slight settling zoom.</summary>
    void CrossFade(Bitmap bmp, string logo, int ms)
    {
        var layer = MakeLayer(bmp, logo, out _layerPoster, out _layerLogo);
        _layer = layer;
        layer.Opacity = 0;
        layer.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("scale(1.045)");
        layer.Transitions = new Avalonia.Animation.Transitions
        {
            new Avalonia.Animation.DoubleTransition
            {
                Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(ms),
                Easing = new Avalonia.Animation.Easings.CubicEaseInOut(),
            },
            new Avalonia.Animation.TransformOperationsTransition
            {
                Property = RenderTransformProperty, Duration = TimeSpan.FromMilliseconds(ms + 900),
                Easing = new Avalonia.Animation.Easings.QuinticEaseOut(),
            },
        };
        HeroArt.Children.Add(layer);
        while (HeroArt.Children.Count > 3) HeroArt.Children.RemoveAt(0); // lots of quick clicks
        // Start once it's on screen, so the change animates.
        Dispatcher.UIThread.Post(() =>
        {
            layer.Opacity = 1;
            layer.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("scale(1)");
        }, DispatcherPriority.Render);
        DispatcherTimer.RunOnce(() =>
        {
            // Everything under the new picture has gone from view.
            int at = HeroArt.Children.IndexOf(layer);
            for (int i = at - 1; i >= 0; i--) HeroArt.Children.RemoveAt(i);
        }, TimeSpan.FromMilliseconds(ms + 60));
    }

    /// <summary>Wide pictures fill the area; posters sit on the right on a blurred copy; no picture → the logo on a colour wash.</summary>
    Panel MakeLayer(Bitmap bmp, string logo, out Border posterFrame, out Image logoImg)
    {
        var g = new Panel { Background = MainWindow.Res("BgBrush"), RenderTransformOrigin = new RelativePoint(0.62, 0.4, RelativeUnit.Relative) };
        posterFrame = null; logoImg = null;
        bool wide = bmp != null && bmp.PixelSize.Width >= bmp.PixelSize.Height * 1.25;
        double side = Math.Clamp(Bounds.Width * 0.08, 40, 160);
        if (bmp == null)
        {
            g.Children.Add(new Border { Background = WashBrush });
            if (logo != null)
            {
                logoImg = new Image
                {
                    Width = 360, Height = 200, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, side, 60),
                };
                ImageLoader.SetDecodeWidth(logoImg, 720);
                ImageLoader.SetUrl(logoImg, logo);
                g.Children.Add(logoImg);
            }
        }
        else if (wide)
        {
            g.Children.Add(new Image { Source = bmp, Stretch = Stretch.UniformToFill, VerticalAlignment = VerticalAlignment.Top });
        }
        else
        {
            // The blurred fill: a tiny copy of the poster, smoothly scaled up – looks like a heavy blur and costs
            // almost nothing to draw (a real blur effect would be redrawn on every frame of the fade).
            Bitmap small = null;
            try
            {
                int w = 36, h = Math.Max(1, (int)Math.Round(36.0 * bmp.PixelSize.Height / Math.Max(1, bmp.PixelSize.Width)));
                small = bmp.CreateScaledBitmap(new PixelSize(w, h), BitmapInterpolationMode.HighQuality);
            }
            catch { }
            var blur = new Image { Source = small ?? bmp, Stretch = Stretch.UniformToFill, Opacity = 0.6 };
            RenderOptions.SetBitmapInterpolationMode(blur, BitmapInterpolationMode.HighQuality);
            g.Children.Add(blur);
            double ph = Hero.Height * 0.66;
            posterFrame = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, side, 60), CornerRadius = new CornerRadius(12), ClipToBounds = true,
                Height = ph, Width = ph * bmp.PixelSize.Width / Math.Max(1, bmp.PixelSize.Height),
                BoxShadow = BoxShadows.Parse("0 10 40 0 #8C000000"),
                Child = new Image { Source = bmp, Stretch = Stretch.UniformToFill },
                Tag = bmp,
            };
            g.Children.Add(posterFrame);
        }
        return g;
    }

    void Home_SizeChanged()
    {
        Hero.Height = Math.Clamp(Bounds.Height * 0.74, 420, 780);
        double side = Math.Clamp(Bounds.Width * 0.08, 40, 160);
        if (_layerLogo != null) _layerLogo.Margin = new Thickness(0, 0, side, 60);
        if (_layerPoster is { Tag: Bitmap b })
        {
            _layerPoster.Margin = new Thickness(0, 0, side, 60);
            _layerPoster.Height = Hero.Height * 0.66;
            _layerPoster.Width = _layerPoster.Height * b.PixelSize.Width / Math.Max(1, b.PixelSize.Height);
        }
        HeroText.MaxWidth = Math.Max(360, Math.Min(720, Bounds.Width - 120));
    }

    void Hero_PointerEntered(object sender, PointerEventArgs e) => _heroHover = true;
    void Hero_PointerExited(object sender, PointerEventArgs e) => _heroHover = false;

    void HeroNext_Click(object sender, RoutedEventArgs e) => Step(+1);

    void HeroDot_PointerPressed(object sender, PointerPressedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not Dot d) return;
        int i = (HeroDots.ItemsSource as List<Dot>)?.IndexOf(d) ?? -1;
        if (i < 0 || i == _index) return;
        _index = i;
        Show(i, animate: true);
    }

    void HeroPrimary_Click(object sender, RoutedEventArgs e)
    {
        if (_index < _slides.Count) _slides[_index].Primary?.Invoke();
    }

    void HeroSecondary_Click(object sender, RoutedEventArgs e)
    {
        if (_index < _slides.Count) _slides[_index].Secondary?.Invoke();
    }

    void ViewAll_Click(object sender, RoutedEventArgs e)
    {
        var mw = MainWindow.Instance;
        if (mw == null) return;
        switch ((sender as Control)?.Tag as string)
        {
            case "fav": mw.NavGuide.IsChecked = true; Guide.ShowAndSelect(GuideView.FavId, null); break;
            case "recent": mw.NavGuide.IsChecked = true; Guide.ShowAndSelect(GuideView.RecentId, null); break;
            case "films": mw.NavFilms.IsChecked = true; break;
            case "shows": mw.NavShows.IsChecked = true; break;
            case "mylist":
                // Opens on the kind you saved most recently (films or shows).
                mw.OpenLibraryCategory(HistoryStore.MyList.FirstOrDefault()?.Kind != "series", LibraryView.MyListId);
                break;
        }
    }

    void UpdateAccount()
    {
        var acc = DataService.Instance.Catalog.Account;
        if (acc == null) { AccountStrip.IsVisible = false; return; }
        AccountStrip.IsVisible = true;

        var parts = new List<string>();
        var status = string.IsNullOrEmpty(acc.Status) ? "Unknown" : char.ToUpper(acc.Status[0]) + acc.Status.Substring(1);
        parts.Add((acc.Trial ? "Trial · " : "Subscription ") + status.ToLowerInvariant());
        int? days = null;
        if (acc.ExpiresUtc is DateTime exp)
        {
            days = (int)Math.Floor((exp - DateTime.UtcNow).TotalDays);
            parts.Add(days < 0 ? $"expired {exp.ToLocalTime():d MMM yyyy}"
                    : days == 0 ? "expires today"
                    : $"expires {exp.ToLocalTime():d MMM yyyy} ({days} day{(days == 1 ? "" : "s")})");
        }
        else parts.Add("no expiry date");
        if (acc.MaxConnections > 0) parts.Add($"{acc.ActiveConnections} of {acc.MaxConnections} connection{(acc.MaxConnections == 1 ? "" : "s")} in use");
        AccountText.Text = string.Join("  ·  ", parts);

        bool bad = days < 0 || !string.Equals(acc.Status, "active", StringComparison.OrdinalIgnoreCase);
        bool warn = days <= 14 || (acc.MaxConnections > 0 && acc.ActiveConnections >= acc.MaxConnections);
        AccountDot.Fill = new SolidColorBrush(bad ? Color.FromRgb(0xF8, 0x71, 0x71)
                                                                : warn ? Color.FromRgb(0xFB, 0xBF, 0x24)
                                                                : Color.FromRgb(0x4A, 0xDE, 0x80));
    }

    HomeChannelCard NowCard(GuideRow r, string listId, EpgData epg, DateTime now)
    {
        var p = epg.At(Guide.EpgIdOf(r), now);
        return new HomeChannelCard
        {
            Row = r,
            ListId = listId,
            Title = p?.Title ?? "No guide information",
            When = p != null ? $"{p.Start:HH:mm} – {p.End:HH:mm}" : "",
            Progress = p == null ? 0 : (now - p.Start).TotalSeconds / Math.Max(1, (p.End - p.Start).TotalSeconds),
            GenreBrush = Genres.Brush(p?.Genre),
        };
    }

    static string Left(long ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : $"{Math.Max(1, t.Minutes)} min";
    }

    // ------------------------------------------------------------------ interaction

    void Channel_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not HomeChannelCard c) return;
        if (c.Upcoming != null && c.Upcoming.Start > DateTime.Now)
        {
            // Not on yet: open the guide on that programme.
            MainWindow.Instance?.ShowInGuide(c.Row, c.Upcoming);
            return;
        }
        // Channel up/down in the player then moves through this row's list (favourites, recent, all).
        Guide.ShowAndSelect(c.ListId, c.Row);
        MainWindow.Instance?.PlayLive(c.Row.Channel, true);
    }

    /// <summary>Right-click a programme that hasn't started yet: set or cancel a reminder, or record.</summary>
    void Card_PointerReleased(object sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Right) return;
        if ((sender as Control)?.DataContext is not HomeChannelCard c || c.Upcoming == null || c.Upcoming.Start <= DateTime.Now) return;
        e.Handled = true;
        bool set = ReminderService.Has(c.Row.Channel.Id, c.Upcoming.Start);
        var menu = new ContextMenu();
        var recItem = new MenuItem { Header = RecordUi.IsRecording(c.Row, c.Upcoming) ? "Cancel recording" : "Record" };
        recItem.Click += (_, _) => RecordUi.ToggleProgramme(c.Row, c.Upcoming);
        var item = new MenuItem { Header = set ? "Cancel reminder" : $"Remind me ({c.Upcoming.Start:ddd HH:mm})" };
        item.Click += (_, _) =>
        {
            bool on = ReminderService.Toggle(c.Row.Channel.Id, c.Row.DisplayName, c.Upcoming);
            MainWindow.Instance?.ShowToast(on ? $"Reminder set for {c.Upcoming.Title}" : "Reminder removed");
        };
        var guide = new MenuItem { Header = "Show in Live TV" };
        guide.Click += (_, _) => MainWindow.Instance?.ShowInGuide(c.Row, c.Upcoming);
        menu.Items.Add(recItem);
        menu.Items.Add(item);
        menu.Items.Add(guide);
        menu.Open(sender as Control);
    }

    void Resume_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not HomeResumeCard c) return;
        var item = DataService.Instance.ResumeItem(c.Entry);
        if (item == null) { MainWindow.Instance?.ShowToast("That title isn't in your playlist any more."); return; }
        MainWindow.Instance?.PlayVod(item, resume: true);
    }

    internal int SelfTestMyListShown => MyListSection.IsVisible ? (MyListList.ItemsSource as System.Collections.ICollection)?.Count ?? 0 : 0;

    void Poster_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is HomePosterCard c) MainWindow.Instance?.OpenLibraryItem(c.IsMovie, c.Id);
    }

    /// <summary>Right-click a film or show: add to / remove from My List.</summary>
    void Poster_PointerReleased(object sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Right || (sender as Control)?.DataContext is not HomePosterCard c) return;
        string kind = c.IsMovie ? "movie" : "series";
        bool saved = HistoryStore.IsSaved(kind, c.Id);
        var menu = new ContextMenu();
        var open = new MenuItem { Header = c.IsMovie ? "Open film" : "Open show" };
        open.Click += (_, _) => MainWindow.Instance?.OpenLibraryItem(c.IsMovie, c.Id);
        var save = new MenuItem
        {
            Header = saved ? "Remove from My List" : "Add to My List",
            Icon = new TextBlock { Text = saved ? Dingus.Icons.Close : Dingus.Icons.Plus, Classes = { "icon" } },
        };
        save.Click += (_, _) =>
        {
            bool now = HistoryStore.ToggleSaved(kind, c.Id, c.Title, c.Image);
            MainWindow.Instance?.ShowToast(now ? $"Added “{c.Title}” to My List" : $"Removed “{c.Title}” from My List");
        };
        menu.Items.Add(open);
        menu.Items.Add(save);
        menu.Open(sender as Control);
        e.Handled = true;
    }

    /// <summary>Mouse wheel scrolls the page (not the row it's over); Shift + wheel scrolls the row sideways.</summary>
    void Row_PreviewMouseWheel(object sender, PointerWheelEventArgs e)
    {
        if (sender is not ScrollViewer row) return;
        e.Handled = true;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) row.Offset = row.Offset.WithX(Math.Max(0, row.Offset.X - e.Delta.Y * 60));
        else Scroller.Offset = Scroller.Offset.WithY(Math.Max(0, Scroller.Offset.Y - e.Delta.Y * 60));
    }
}
