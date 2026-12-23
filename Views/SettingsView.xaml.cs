using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Dingus.Models;
using Dingus.Services;

namespace Dingus.Views;

public partial class SettingsView : UserControl, IPage
{
    bool _loading;
    string _kind = "live";

    public string Title => "Settings";
    public bool SupportsSearch => false;
    public string SearchHint => "";

    public SettingsView()
    {
        InitializeComponent();
        DataService.Instance.CatalogChanged += () => { if (IsVisible) Populate(); };
        DataService.Instance.AccountChanged += () => { if (IsVisible) Populate(); };
        PowerService.Changed += () => { if (IsVisible && S.BatteryAware) BatteryStatus.Text = PowerService.Describe(); };
        DataService.Instance.EpgChanged += () => { if (IsVisible) PopulateStatus(); };
        DataService.Instance.BusyChanged += (busy, _) => { if (!busy && IsVisible) PopulateStatus(); };

    }

    public void ApplySearch(string query) { }
    public void OnShown() => Populate();

    /// <summary>The category list can be thousands of tick boxes – drop them while Settings isn't open.</summary>
    public void OnHidden()
    {
        CategoryChecks.ItemsSource = null;
        PlaylistPanel.Children.Clear();
    }

    static AppSettings S => SettingsStore.Current;

    // ------------------------------------------------------------------ populate

    void Populate()
    {
        _loading = true;
        try
        {
            PopulatePlaylists();
            PopulateStatus();
            PopulateVpn();

            var p = DataService.Instance.Active;
            PopulateGuideSources();
            AutoRefreshToggle.IsChecked = S.AutoRefresh;
            HwToggle.IsChecked = S.HardwareDecoding;
            AfrToggle.IsChecked = S.AdaptiveFrameRate;
            MergeToggle.IsChecked = S.MergeDuplicates;
            DividersToggle.IsChecked = S.RemoveDividers;
            MergeCatsToggle.IsChecked = S.MergeCategories;
            PopulateMerges();
            StartGuideToggle.IsChecked = S.StartOnGuide;
            BatteryToggle.IsChecked = S.BatteryAware;
            LowMemToggle.IsChecked = S.LowMemoryInterface;
            TimeshiftToggle.IsChecked = S.Timeshift;
            CheckChip(AudioLangChips, S.AudioLanguage ?? "");
            CheckChip(SubLangChips, S.SubtitleLanguage ?? "");
            NightToggle.IsChecked = S.NightMode;
            EvenVolumeToggle.IsChecked = S.EvenVolume;
            PopulateParental();
            AutoUpdateToggle.IsChecked = S.AutoUpdate;
            CheckChip(TimeshiftChips, S.TimeshiftMinutes.ToString());
            S.StartWithWindows = ThemeService.IsStartWithWindows(); // the installer can switch it on too
            StartWinToggle.IsChecked = S.StartWithWindows;
            ArtToggle.IsChecked = S.OnlineArtwork;
            CheckChip(ThemeChips, S.Theme ?? "midnight");
            BuildAccentChips();
            BatteryStatus.Text = S.BatteryAware ? PowerService.Describe() : "";
            CheckChip(QualityChips, S.PreferredQuality ?? "best");
            CheckChip(IntervalChips, S.RefreshIntervalHours.ToString());
            CheckChip(ShiftChips, S.EpgShiftMinutes.ToString());
            CheckChip(FormatChips, S.PreferHls ? "hls" : "ts");
            CheckChip(BufferChips, S.NetworkCachingMs.ToString());
            CheckChip(CatKindChips, _kind);
            PopulateCategories();

            var bytes = ImageLoader.DiskCacheBytes();
            CacheText.Text = $"{bytes / 1024.0 / 1024.0:0.0} MB on disk";
            var v = typeof(SettingsView).Assembly.GetName().Version;
            VersionText.Text = $"Dingus {v?.ToString(3)}  ·  Video engine: VLC  ·  Using {Memory.WorkingSetMB():N0} MB of memory";
        }
        finally { _loading = false; }
    }

    // ------------------------------------------------------------------ languages & night mode

    void AudioLang_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: string t }) return;
        S.AudioLanguage = t.Length == 0 ? null : t;
        SettingsStore.Save();
    }

    void SubLang_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: string t }) return;
        S.SubtitleLanguage = t.Length == 0 ? null : t;
        SettingsStore.Save();
    }

    void EvenVolume_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.EvenVolume = EvenVolumeToggle.IsChecked == true;
        SettingsStore.Save();
        MainWindow.Instance?.ApplySoundSettings();
    }

    void Night_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.NightMode = NightToggle.IsChecked == true;
        SettingsStore.Save();
        MainWindow.Instance?.ApplySoundSettings();
    }

    // ------------------------------------------------------------------ updates

    async void CheckUpdates_Click(object sender, RoutedEventArgs e) => await Updater.CheckAsync(Window.GetWindow(this), manual: true);

    void ReleaseNotes_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(Updater.ReleasesPage) { UseShellExecute = true }); } catch { }
    }

    void AutoUpdate_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.AutoUpdate = AutoUpdateToggle.IsChecked == true;
        SettingsStore.Save();
    }

    // ------------------------------------------------------------------ parental controls

    string _lockKind = "live";

    void PopulateParental()
    {
        bool pin = Parental.HasPin;
        PinButton.Content = pin ? "Change PIN" : "Set a PIN";
        RemovePinButton.Visibility = pin ? Visibility.Visible : Visibility.Collapsed;
        LockNowButton.Visibility = pin && Parental.Unlocked ? Visibility.Visible : Visibility.Collapsed;
        PinStatus.Text = !pin ? "Set a 4–8 digit PIN to lock categories (e.g. adult channels and films)."
            : Parental.Unlocked ? "Unlocked until Dingus closes – locked categories are showing."
            : "On – locked categories are hidden until the PIN is entered.";
        LockPanel.Visibility = pin ? Visibility.Visible : Visibility.Collapsed;
        AutoLockToggle.IsChecked = S.AutoLockAdult;
        CheckChip(LockKindChips, _lockKind);
        if (pin) PopulateLocks();
    }

    void PopulateLocks()
    {
        var data = DataService.Instance.Catalog;
        var cats = _lockKind switch { "vod" => data.VodCategories, "series" => data.SeriesCategories, _ => data.LiveCategories };
        var p = DataService.Instance.Active;
        var manual = new HashSet<string>(p?.LockedCategories ?? new List<string>());
        var boxes = new List<CheckBox>(cats.Count);
        foreach (var c in cats)
        {
            bool auto = S.AutoLockAdult && Parental.IsAdultName(c.Name);
            var cb = new CheckBox
            {
                Content = new TextBlock { Text = c.Name, TextTrimming = TextTrimming.CharacterEllipsis },
                IsChecked = auto || manual.Contains(_lockKind + ":" + c.Id),
                IsEnabled = !auto,
                Style = (Style)FindResource("Tick"),
                Tag = c.Id,
                ToolTip = auto ? c.Name + " (locked automatically)" : c.Name,
            };
            cb.Checked += Lock_Toggled;
            cb.Unchecked += Lock_Toggled;
            boxes.Add(cb);
        }
        LockChecks.ItemsSource = boxes;
    }

    void Lock_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not CheckBox { Tag: string id } cb) return;
        var p = DataService.Instance.Active;
        if (p == null) return;
        bool on = cb.IsChecked == true, unlocked = false;
        var kind = _lockKind;
        if (!on && Parental.Active) // taking a lock off needs the PIN
        {
            if (!Parental.TryUnlock(Window.GetWindow(this))) { _loading = true; cb.IsChecked = true; _loading = false; return; }
            unlocked = true;
        }
        foreach (var member in DataService.Instance.MembersOf(kind, id)) // (every category in a merged one)
        {
            var key = kind + ":" + member;
            p.LockedCategories.Remove(key);
            if (on) p.LockedCategories.Add(key);
        }
        SettingsStore.Save();
        if (Parental.Active) DataService.Instance.NotifyCatalogChanged();
        if (unlocked) Populate();
    }

    void LockKind_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: string t }) return;
        _lockKind = t;
        PopulateLocks();
    }

    void AutoLock_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool on = AutoLockToggle.IsChecked == true, unlocked = false;
        if (!on && Parental.Active) // taking the locks off needs the PIN
        {
            if (!Parental.TryUnlock(Window.GetWindow(this))) { _loading = true; AutoLockToggle.IsChecked = true; _loading = false; return; }
            unlocked = true;
        }
        S.AutoLockAdult = on;
        SettingsStore.Save();
        if (Parental.Active) DataService.Instance.NotifyCatalogChanged();
        if (unlocked) Populate(); else PopulateLocks();
    }

    void Pin_Click(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        if (Parental.HasPin && !Parental.Unlocked && !Parental.TryUnlock(owner)) return; // prove you know the old one
        var pin = Parental.AskPin(owner, Parental.HasPin ? "New PIN" : "Set a PIN", "4 to 8 digits. You'll need it to see locked categories.");
        if (pin == null) return;
        var again = Parental.AskPin(owner, "Confirm PIN", "Type the same PIN again.");
        if (again == null) return;
        if (again != pin) { MainWindow.Instance?.ShowToast("The PINs didn't match – nothing changed."); return; }
        Parental.SetPin(pin);
        MainWindow.Instance?.ShowToast("PIN set. Locked categories are now hidden.");
        Populate();
    }

    void RemovePin_Click(object sender, RoutedEventArgs e)
    {
        if (!Parental.TryUnlock(Window.GetWindow(this))) return;
        Parental.SetPin(null);
        MainWindow.Instance?.ShowToast("PIN removed – nothing is locked.");
        Populate();
    }

    void LockNow_Click(object sender, RoutedEventArgs e)
    {
        Parental.Lock();
        Populate();
    }

    // ------------------------------------------------------------------ backup & restore

    void Backup_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Back up Dingus",
            FileName = $"Dingus backup {DateTime.Now:yyyy-MM-dd}.zip",
            Filter = "Dingus backup (*.zip)|*.zip",
            DefaultExt = ".zip",
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            Backup.Create(dlg.FileName, BackupPasswordsToggle.IsChecked == true);
            MainWindow.Instance?.ShowToast("Backup saved.");
        }
        catch (Exception ex) { Log.Error(ex); MainWindow.Instance?.ShowToast("Couldn't save the backup: " + ex.Message); }
    }

    void Restore_Click(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Restore a Dingus backup", Filter = "Dingus backup (*.zip)|*.zip" };
        if (dlg.ShowDialog(owner) != true) return;
        string what;
        try { what = Backup.Describe(dlg.FileName); }
        catch (Exception ex) { MainWindow.Instance?.ShowToast(ex.Message); return; }
        var ok = MessageBox.Show(owner,
            $"Restore this backup?\n\n{what}\n\nYour current settings, playlists, favourites, history and reminders will be replaced, and Dingus will restart.",
            "Restore backup", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (ok != MessageBoxResult.OK) return;
        try { Backup.Restore(dlg.FileName); }
        catch (Exception ex) { Log.Error(ex); MainWindow.Instance?.ShowToast("Couldn't restore: " + ex.Message); return; }
        App.Restart(saveState: false);
    }

    void EditChannels_Click(object sender, RoutedEventArgs e) => MainWindow.Instance?.OpenChannelEditor();

    void Timeshift_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.Timeshift = TimeshiftToggle.IsChecked == true;
        SettingsStore.Save();
    }

    void TimeshiftLen_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: string t } || !int.TryParse(t, out var m)) return;
        S.TimeshiftMinutes = m;
        SettingsStore.Save();
    }

    // ------------------------------------------------------------------ appearance

    // What the app started with – the restart bar shows only when that's been changed.
    static readonly string StartTheme = SettingsStore.Current.Theme, StartAccent = SettingsStore.Current.Accent;

    void BuildAccentChips()
    {
        if (AccentChips.Children.Count == 0)
            foreach (var (id, name, color) in ThemeService.Accents)
            {
                var swatch = new System.Windows.Shapes.Ellipse
                {
                    Width = 12, Height = 12, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center,
                    Fill = new System.Windows.Media.SolidColorBrush(color),
                };
                var content = new StackPanel { Orientation = Orientation.Horizontal };
                content.Children.Add(swatch);
                content.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
                var rb = new RadioButton { Style = (Style)FindResource("Chip"), Content = content, Tag = id, GroupName = "Accent" };
                rb.Checked += Accent_Checked;
                AccentChips.Children.Add(rb);
            }
        foreach (var rb in AccentChips.Children.OfType<RadioButton>())
            rb.IsChecked = (rb.Tag as string) == (S.Accent ?? "blue");
        UpdateRestartBar();
    }

    void Theme_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: string t }) return;
        S.Theme = t;
        SettingsStore.Save();
        UpdateRestartBar();
    }

    void Accent_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: string t }) return;
        S.Accent = t;
        SettingsStore.Save();
        UpdateRestartBar();
    }

    void UpdateRestartBar() =>
        RestartBar.Visibility = S.Theme != StartTheme || S.Accent != StartAccent ? Visibility.Visible : Visibility.Collapsed;

    void Restart_Click(object sender, RoutedEventArgs e) => App.Restart();

    void Art_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.OnlineArtwork = ArtToggle.IsChecked == true;
        SettingsStore.Save();
    }

    void StartWin_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.StartWithWindows = StartWinToggle.IsChecked == true;
        ThemeService.ApplyStartWithWindows(S.StartWithWindows);
        SettingsStore.Save();
    }

    static void CheckChip(Panel panel, string tag)
    {
        foreach (var rb in panel.Children.OfType<RadioButton>())
            rb.IsChecked = (rb.Tag as string) == tag;
    }

    void PopulatePlaylists()
    {
        PlaylistPanel.Children.Clear();
        var active = DataService.Instance.Active;
        foreach (var p in S.Playlists)
        {
            bool isActive = p == active;
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(buttons, Dock.Right);
            if (!isActive) buttons.Children.Add(MakeButton("Use", "PrimaryButton", () => UsePlaylist(p)));
            buttons.Children.Add(MakeButton("Edit", "BaseButton", () => EditPlaylist(p)));
            buttons.Children.Add(MakeButton("Delete", "DangerButton", () => DeletePlaylist(p)));
            row.Children.Add(buttons);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var title = new StackPanel { Orientation = Orientation.Horizontal };
            title.Children.Add(new TextBlock { Text = p.Name, FontSize = 15, FontWeight = FontWeights.SemiBold });
            if (isActive)
            {
                var badge = new Border
                {
                    Background = (System.Windows.Media.Brush)FindResource("AccentSoftBrush"),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(7, 1, 7, 2),
                    Margin = new Thickness(10, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = "In use", FontSize = 11 },
                };
                title.Children.Add(badge);
            }
            info.Children.Add(title);
            info.Children.Add(new TextBlock
            {
                Text = p.Description,
                FontSize = 12,
                Margin = new Thickness(0, 3, 0, 0),
                Foreground = (System.Windows.Media.Brush)FindResource("MutedBrush"),
            });
            row.Children.Add(info);
            PlaylistPanel.Children.Add(row);
        }
        if (S.Playlists.Count == 0)
            PlaylistPanel.Children.Add(new TextBlock
            {
                Text = "No playlists yet.",
                Foreground = (System.Windows.Media.Brush)FindResource("MutedBrush"),
                Margin = new Thickness(0, 0, 0, 8),
            });
    }

    Button MakeButton(string text, string style, Action onClick)
    {
        var b = new Button { Content = text, Style = (Style)FindResource(style), Margin = new Thickness(8, 0, 0, 0) };
        b.Click += (_, _) => onClick();
        return b;
    }

    void PopulateStatus()
    {
        var ds = DataService.Instance;
        var p = ds.Active;
        PlaylistUpdated.Text = p == null || p.LastRefreshUtc == default
            ? "Never refreshed"
            : $"Last updated {Ago(p.LastRefreshUtc)} · {ds.Catalog.Channels.Count:N0} channels, {ds.Catalog.Movies.Count:N0} films, {ds.Catalog.Series.Count:N0} shows";
        EpgUpdated.Text = p == null || p.LastEpgRefreshUtc == default
            ? "Never downloaded"
            : $"Last updated {Ago(p.LastEpgRefreshUtc)}";
        // (Not while you're changing an address: this runs whenever an update starts or ends, and what you'd typed went.)
        if (GuideSourcesList.ItemsSource is not IEnumerable<GuideSourceItem> now || !now.Any(x => x.Editing)) PopulateGuideSources();
        EpgMatchText.Text = ds.Catalog.Channels.Count == 0
            ? ""
            : $"{ds.Epg.MatchedChannels:N0} of {ds.Catalog.Channels.Count:N0} channels have guide data.";

        var acc = ds.Catalog.Account;
        AccountSection.Visibility = acc == null ? Visibility.Collapsed : Visibility.Visible;
        if (acc != null)
        {
            AccStatus.Text = (acc.Trial ? "Trial · " : "") + Capitalise(acc.Status);
            AccExpiry.Text = acc.ExpiresUtc is DateTime exp ? exp.ToLocalTime().ToString("d MMM yyyy") : "Never";
            AccConnections.Text = acc.MaxConnections > 0 ? $"{acc.ActiveConnections} of {acc.MaxConnections} in use" : "—";
        }
    }

    static string Capitalise(string s) => string.IsNullOrEmpty(s) ? "Unknown" : char.ToUpper(s[0]) + s.Substring(1);

    static string Ago(DateTime utc)
    {
        var d = DateTime.UtcNow - utc;
        if (d.TotalMinutes < 1) return "just now";
        if (d.TotalMinutes < 60) return $"{(int)d.TotalMinutes} min ago";
        if (d.TotalHours < 24) return $"{(int)d.TotalHours} h ago";
        return utc.ToLocalTime().ToString("d MMM, HH:mm");
    }

    void PopulateCategories()
    {
        var data = DataService.Instance.Catalog;
        var cats = _kind switch
        {
            "vod" => data.VodCategories,
            "series" => data.SeriesCategories,
            _ => data.LiveCategories,
        };
        var hidden = DataService.Instance.HiddenSet(_kind, includeLocked: false);
        var boxes = new List<CheckBox>(cats.Count);
        foreach (var c in cats)
        {
            var cb = new CheckBox
            {
                Content = new TextBlock { Text = c.Name, TextTrimming = TextTrimming.CharacterEllipsis },
                IsChecked = !hidden.Contains(c.Id),
                Style = (Style)FindResource("Tick"),
                Tag = c.Id,
                ToolTip = c.Name,
            };
            cb.Checked += Category_Toggled;
            cb.Unchecked += Category_Toggled;
            boxes.Add(cb);
        }
        CategoryChecks.ItemsSource = boxes;
        NoCategories.Visibility = cats.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ playlists

    async void AddPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new PlaylistDialog(null) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;
        S.Playlists.Add(dlg.Result);
        S.ActivePlaylistId = dlg.Result.Id;
        SettingsStore.Save();
        MainWindow.Instance?.OnPlaylistChanged();
        Populate();
        await DataService.Instance.LoadActiveAsync();
    }

    async void UsePlaylist(PlaylistConfig p)
    {
        S.ActivePlaylistId = p.Id;
        SettingsStore.Save();
        MainWindow.Instance?.OnPlaylistChanged();
        Populate();
        await DataService.Instance.LoadActiveAsync();
    }

    async void EditPlaylist(PlaylistConfig p)
    {
        var dlg = new PlaylistDialog(p) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;
        SettingsStore.Save();
        Populate();
        if (p == DataService.Instance.Active)
        {
            MainWindow.Instance?.OnPlaylistChanged();
            await DataService.Instance.LoadActiveAsync();
            await DataService.Instance.RefreshAsync();
        }
    }

    async void DeletePlaylist(PlaylistConfig p)
    {
        var r = MessageBox.Show(Window.GetWindow(this), $"Remove the playlist “{p.Name}”?\n\nIts cached channels and guide will be deleted.",
            "Remove playlist", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes) return;
        bool wasActive = p == DataService.Instance.Active;
        S.Playlists.Remove(p);
        DataService.Instance.DeletePlaylistData(p);
        if (wasActive) S.ActivePlaylistId = S.Playlists.FirstOrDefault()?.Id;
        SettingsStore.Save();
        Populate();
        if (wasActive)
        {
            MainWindow.Instance?.OnPlaylistChanged();
            await DataService.Instance.LoadActiveAsync();
        }
    }

    // ------------------------------------------------------------------ refresh

    async void RefreshPlaylist_Click(object sender, RoutedEventArgs e) => await DataService.Instance.RefreshAsync();

    async void FullRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(Window.GetWindow(this), "Download everything for this playlist again from the main server?\n\nWhat you have now is kept until the new copy has arrived, and Continue watching and My List are kept.",
                "Full refresh", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        await DataService.Instance.FullRefreshAsync();
    }

    CancellationTokenSource _checkCts;

    async void CheckEverything_Click(object sender, RoutedEventArgs e)
    {
        _checkCts?.Cancel();
        _checkCts = new CancellationTokenSource();
        var ct = _checkCts.Token;
        var items = new System.Collections.ObjectModel.ObservableCollection<CheckItem>();
        CheckList.ItemsSource = items;
        CheckSummary.Text = "Checking…";
        CheckAgainButton.Visibility = Visibility.Collapsed;
        SettingsScroll.Visibility = Visibility.Collapsed;
        Motion.FadeIn(CheckPage, fromY: 8);
        await Checks.RunAsync(r => Dispatcher.Invoke(() => { if (!ct.IsCancellationRequested) items.Add(new CheckItem { Title = r.Title, Detail = r.Detail, State = r.State }); }), ct);
        if (ct.IsCancellationRequested) return;
        int fine = items.Count(i => i.IsOk), look = items.Count - fine;
        CheckSummary.Text = $"Finished {DateTime.Now:HH:mm}  ·  {fine} fine" + (look > 0 ? $", {look} to look at" : "");
        CheckAgainButton.Visibility = Visibility.Visible;
    }

    void CheckBack_Click(object sender, RoutedEventArgs e)
    {
        _checkCts?.Cancel();
        CheckPage.Visibility = Visibility.Collapsed;
        SettingsScroll.Visibility = Visibility.Visible;
    }
    async void RefreshEpg_Click(object sender, RoutedEventArgs e) => await DataService.Instance.RefreshEpgAsync();

    void AutoRefresh_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.AutoRefresh = AutoRefreshToggle.IsChecked == true;
        SettingsStore.Save();
    }

    void Interval_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || !TryTag(sender, out var v)) return;
        S.RefreshIntervalHours = v;
        SettingsStore.Save();
    }

    // ------------------------------------------------------------------ guide

    async void Shift_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || !TryTag(sender, out var v)) return;
        S.EpgShiftMinutes = v;
        SettingsStore.Save();
        await DataService.Instance.ReloadEpgAsync();
    }

    // ------------------------------------------------------------------ categories

    void Kind_Checked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string k) return;
        _kind = k;
        if (!_loading) PopulateCategories();
    }

    void Category_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not CheckBox cb || cb.Tag is not string id) return;
        DataService.Instance.SetHidden(_kind, id, cb.IsChecked != true);
    }

    void ShowAll_Click(object sender, RoutedEventArgs e) => SetAll(true);
    void HideAll_Click(object sender, RoutedEventArgs e) => SetAll(false);

    void SetAll(bool visible)
    {
        if (CategoryChecks.ItemsSource is not IEnumerable<CheckBox> boxes) return;
        var list = boxes.ToList();
        _loading = true; // tick the boxes without saving once per box
        try { foreach (var cb in list) cb.IsChecked = visible; }
        finally { _loading = false; }
        DataService.Instance.SetHiddenMany(_kind, list.Select(cb => (string)cb.Tag), !visible);
    }

    // ------------------------------------------------------------------ playback

    void Hw_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.HardwareDecoding = HwToggle.IsChecked == true;
        SettingsStore.Save();
    }

    void StartGuide_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.StartOnGuide = StartGuideToggle.IsChecked == true;
        SettingsStore.Save();
    }

    async void MergeCats_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.MergeCategories = MergeCatsToggle.IsChecked == true;
        SettingsStore.Save();
        await DataService.Instance.LoadActiveAsync(); // the saved playlist again, with or without merging
    }

    /// <summary>Your merges: one row each ("UK| Discovery+ → UK| Entertainment", what it did, ✕ to undo).</summary>
    void PopulateMerges()
    {
        MergesList.Children.Clear();
        var merges = DataService.Instance.CategoryMerges();
        MergesBox.Visibility = merges.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        for (int i = 0; i < merges.Count; i++)
        {
            var m = merges[i];
            var undo = new Button { Style = (Style)FindResource("IconButton"), Content = "\uE8BB", FontSize = 10, ToolTip = "Undo this merge", Tag = m.From };
            undo.Click += UndoMerge_Click;
            var row = new DockPanel { Margin = new Thickness(12, 4, 4, 4) };
            DockPanel.SetDock(undo, Dock.Right);
            row.Children.Add(undo);
            var note = new TextBlock { Text = m.Note, Foreground = (System.Windows.Media.Brush)FindResource("MutedBrush"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 6, 0) };
            DockPanel.SetDock(note, Dock.Right);
            row.Children.Add(note);
            var names = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = m.FromName + "  →  " + m.IntoName };
            names.Inlines.Add(new System.Windows.Documents.Run(m.FromName));
            names.Inlines.Add(new System.Windows.Documents.Run("  →  ") { Foreground = (System.Windows.Media.Brush)FindResource("MutedBrush") });
            names.Inlines.Add(new System.Windows.Documents.Run(m.IntoName));
            row.Children.Add(names);
            var b = new Border { Child = row, BorderBrush = (System.Windows.Media.Brush)FindResource("LineBrush"), BorderThickness = new Thickness(0, i == 0 ? 0 : 1, 0, 0) };
            MergesList.Children.Add(b);
        }
    }

    void MergeCategory_Click(object sender, RoutedEventArgs e) => MergeCategoryWindow.Open(Window.GetWindow(this), null);

    async void UndoMerge_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string from) return;
        await DataService.Instance.SetCategoryMergeAsync(from, null);
        MainWindow.Instance?.ShowToast("Merge undone");
    }

    async void Dividers_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.RemoveDividers = DividersToggle.IsChecked == true;
        SettingsStore.Save();
        await DataService.Instance.LoadActiveAsync(); // the saved playlist again, with or without them
    }

    void Merge_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.MergeDuplicates = MergeToggle.IsChecked == true;
        SettingsStore.Save();
        DataService.Instance.NotifyCatalogChanged(); // rebuild the guide with/without merging
    }

    void Quality_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || (sender as FrameworkElement)?.Tag is not string t) return;
        S.PreferredQuality = t;
        SettingsStore.Save();
    }

    void Battery_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.BatteryAware = BatteryToggle.IsChecked == true;
        SettingsStore.Save();
        if (S.BatteryAware) PowerService.ApplyGpuPreference();
        else PowerService.RestoreGpuPreference();
        BatteryStatus.Text = S.BatteryAware ? PowerService.Describe() + " Takes effect from the next channel you open." : "";
    }

    void LowMem_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.LowMemoryInterface = LowMemToggle.IsChecked == true;
        SettingsStore.Save();
    }


    void Afr_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.AdaptiveFrameRate = AfrToggle.IsChecked == true;
        SettingsStore.Save();
    }

    void Format_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || (sender as FrameworkElement)?.Tag is not string t) return;
        S.PreferHls = t == "hls";
        SettingsStore.Save();
    }

    void Buffer_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || !TryTag(sender, out var v)) return;
        S.NetworkCachingMs = v;
        SettingsStore.Save();
    }

    // ------------------------------------------------------------------ storage

    void ClearImages_Click(object sender, RoutedEventArgs e)
    {
        ImageLoader.ClearDiskCache();
        CacheText.Text = "0.0 MB on disk";
    }

    void OpenData_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.Root}\"") { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error(ex); }
    }

    static bool TryTag(object sender, out int value)
    {
        value = 0;
        return (sender as FrameworkElement)?.Tag is string s && int.TryParse(s, out value);
    }

    // ------------------------------------------------------------------ VPN

    bool _vpnSync, _vpnHooked;

    void PopulateVpn()
    {
        if (!_vpnHooked) { _vpnHooked = true; Vpn.Changed += () => UI(() => { if (IsVisibleNow) PopulateVpn(); }); }
        _vpnSync = true;
        try
        {
            var locs = Vpn.Locations();
            VpnToggle.IsChecked = S.VpnOn;
            VpnStatus.Text = !S.VpnOn ? (locs.Count == 0 ? "Off  ·  add your VPN company's config files first" : "Off")
                : Vpn.Status == Vpn.State.On ? $"● Connected  ·  {Vpn.Note}" : Vpn.Note;
            VpnLocCount.Text = locs.Count == 0 ? "Add config files below" : $"{locs.Count} location{(locs.Count == 1 ? "" : "s")} from your config files";
            VpnLocationButton.Content = (locs.FirstOrDefault(l => l.Name == (Vpn.Current?.Name ?? S.VpnLocation))?.Name ?? (locs.Count > 0 ? locs[0].Name : "None")) + "  ⌄";
            VpnAutoToggle.IsChecked = S.VpnAutoFind;
            VpnStartToggle.IsChecked = S.VpnConnectOnStart;
            VpnKillToggle.IsChecked = S.VpnKillSwitch;
            VpnDnsButton.Content = DnsName(S.VpnDns) + "  ⌄";
        }
        finally { _vpnSync = false; }
    }

    static string DnsName(string d) => d switch { "cloudflare" => "Cloudflare", "google" => "Google", "quad9" => "Quad9", null or "" or "own" => "VPN company's own", var x => x };

    async void VpnToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_vpnSync) return;
        if (VpnToggle.IsChecked == true)
        {
            var problem = await Vpn.TurnOnAsync();
            if (problem != null) { await ShowVpnProblem(problem); }
        }
        else await Vpn.TurnOffAsync();
        PopulateVpn();
    }

    void VpnOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_vpnSync) return;
        S.VpnAutoFind = VpnAutoToggle.IsChecked == true;
        S.VpnConnectOnStart = VpnStartToggle.IsChecked == true;
        bool kill = S.VpnKillSwitch;
        S.VpnKillSwitch = VpnKillToggle.IsChecked == true;
        SettingsStore.Save();
        if (kill != S.VpnKillSwitch) Vpn.KillSwitchChanged();
    }

    async void PickLocation(Vpn.Location l)
    {
        S.VpnLocation = l.Name;
        SettingsStore.Save();
        if (S.VpnOn) { var problem = await Vpn.TurnOnAsync(l); if (problem != null) await ShowVpnProblem(problem); }
        PopulateVpn();
    }

    async void PickDns(string d)
    {
        S.VpnDns = d;
        SettingsStore.Save();
        if (S.VpnOn && Vpn.Current != null) await Vpn.TurnOnAsync(Vpn.Current);
        PopulateVpn();
    }

    bool IsVisibleNow => IsVisible;
    void UI(Action a) => Dispatcher.BeginInvoke(a);

    Task ShowVpnProblem(string problem)
    {
        if (problem.Contains("wireguard.com"))
        {
            if (MessageBox.Show(Window.GetWindow(this), problem + "\n\nOpen the WireGuard download now?", "VPN", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                try { Process.Start(new ProcessStartInfo("https://download.wireguard.com/windows-client/wireguard-installer.exe") { UseShellExecute = true }); } catch (Exception ex) { Log.Error(ex); }
        }
        else MessageBox.Show(Window.GetWindow(this), problem, "VPN", MessageBoxButton.OK, MessageBoxImage.Information);
        return Task.CompletedTask;
    }

    void VpnLocation_Click(object sender, RoutedEventArgs e)
    {
        var locs = Vpn.Locations();
        if (locs.Count == 0) { VpnAdd_Click(sender, e); return; }
        var menu = new ContextMenu { PlacementTarget = VpnLocationButton };
        var cur = Vpn.Current?.Name ?? S.VpnLocation;
        foreach (var l in locs)
        {
            var item = new MenuItem { Header = l.Name, IsChecked = l.Name == cur };
            item.Click += (_, _) => PickLocation(l);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var remove = new MenuItem { Header = "Remove a location" };
        foreach (var l in locs)
        {
            var item = new MenuItem { Header = l.Name };
            item.Click += (_, _) => { Vpn.RemoveLocation(l); PopulateVpn(); };
            remove.Items.Add(item);
        }
        menu.Items.Add(remove);
        menu.IsOpen = true;
    }

    void VpnDns_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = VpnDnsButton };
        foreach (var d in new[] { "own", "cloudflare", "google", "quad9" })
        {
            var item = new MenuItem { Header = DnsName(d), IsChecked = (S.VpnDns ?? "own") == d };
            item.Click += (_, _) => PickDns(d);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    void VpnAdd_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Add your VPN company's WireGuard config files", Filter = "WireGuard config (*.conf)|*.conf", Multiselect = true };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        AddVpnFiles(dlg.FileNames);
    }

    void VpnCard_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void VpnCard_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files) AddVpnFiles(files);
    }

    void AddVpnFiles(IEnumerable<string> files)
    {
        int n = Vpn.AddFiles(files);
        MainWindow.Instance?.ShowToast(n == 0 ? "Those weren't WireGuard config files." : $"Added {n} VPN location{(n == 1 ? "" : "s")}");
        PopulateVpn();
    }

    // ------------------------------------------------------------------ TV guide sources

    void PopulateGuideSources()
    {
        var p = DataService.Instance.Active;
        GuideSourcesList.ItemsSource = p == null ? null : GuideSources.Items(p);
    }

    GuideSourceItem ItemOf(object sender) => (sender as FrameworkElement)?.DataContext as GuideSourceItem;

    /// <summary>The list changed: show it, then update the guide from the sources in their new order.</summary>
    void ApplyGuideSources()
    {
        PopulateGuideSources();
        if (!DataService.Instance.RefreshEpgSoon())
            MainWindow.Instance?.ShowToast("The TV guide updates with your new sources as soon as this update finishes");
    }

    void GuideUp_Click(object sender, RoutedEventArgs e) => MoveGuide(ItemOf(sender), -1);
    void GuideDown_Click(object sender, RoutedEventArgs e) => MoveGuide(ItemOf(sender), 1);

    void MoveGuide(GuideSourceItem it, int delta)
    {
        var p = DataService.Instance.Active;
        if (it == null || p == null) return;
        GuideSources.Move(p, it.Index, it.Index + delta);
        ApplyGuideSources();
    }

    void GuideEdit_Click(object sender, RoutedEventArgs e)
    {
        var it = ItemOf(sender);
        if (it == null) return;
        it.EditText = it.Url;
        it.Editing = true;
    }

    void GuideEditCancel_Click(object sender, RoutedEventArgs e) { if (ItemOf(sender) is { } it) it.Editing = false; }

    void GuideEditSave_Click(object sender, RoutedEventArgs e) => SaveGuideEdit(ItemOf(sender));

    void SaveGuideEdit(GuideSourceItem it)
    {
        var p = DataService.Instance.Active;
        if (it == null || p == null) return;
        if (!GuideSources.Edit(p, it.Index, it.EditText)) { MainWindow.Instance?.ShowToast("That isn't a web address – it should start with http:// or https://"); return; }
        ApplyGuideSources();
    }

    void GuideRemove_Click(object sender, RoutedEventArgs e)
    {
        var p = DataService.Instance.Active;
        if (ItemOf(sender) is not { } it || p == null) return;
        GuideSources.Remove(p, it.Index);
        ApplyGuideSources();
    }

    void GuideProvider_Click(object sender, RoutedEventArgs e)
    {
        var p = DataService.Instance.Active;
        if (p == null || sender is not CheckBox cb) return;
        GuideSources.SetProvider(p, cb.IsChecked == true);
        ApplyGuideSources();
    }

    void GuideAdd_Click(object sender, RoutedEventArgs e)
    {
        var p = DataService.Instance.Active;
        if (p == null || string.IsNullOrWhiteSpace(GuideAddBox.Text)) return;
        if (!GuideSources.Add(p, GuideAddBox.Text)) { MainWindow.Instance?.ShowToast("That isn't a web address – it should start with http:// or https://"); return; }
        GuideAddBox.Text = "";
        ApplyGuideSources();
    }

    void GuideMoveTo(GuideSourceItem from, GuideSourceItem to)
    {
        var p = DataService.Instance.Active;
        if (from == null || to == null || p == null || from.Index == to.Index) return;
        GuideSources.Move(p, from.Index, to.Index);
        ApplyGuideSources();
    }

    void GuideAddBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter) { GuideAdd_Click(sender, e); e.Handled = true; }
    }

    void GuideEditBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (ItemOf(sender) is not { } it) return;
        if (e.Key == System.Windows.Input.Key.Enter) { SaveGuideEdit(it); e.Handled = true; }
        else if (e.Key == System.Windows.Input.Key.Escape) { it.Editing = false; e.Handled = true; }
    }

    Point _gripStart;
    GuideSourceItem _gripItem;

    void GuideGrip_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _gripItem = ItemOf(sender);
        _gripStart = e.GetPosition(this);
    }

    void GuideGrip_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_gripItem == null || e.LeftButton != System.Windows.Input.MouseButtonState.Pressed) { _gripItem = null; return; }
        var d = e.GetPosition(this) - _gripStart;
        if (Math.Abs(d.Y) < 4 && Math.Abs(d.X) < 4) return;
        var item = _gripItem;
        _gripItem = null;
        DragDrop.DoDragDrop((DependencyObject)sender, new DataObject("DingusGuideSource", item), DragDropEffects.Move);
    }

    void GuideRow_DragOver(object sender, DragEventArgs e)
    {
        bool ok = e.Data.GetDataPresent("DingusGuideSource");
        e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
        if (ok && sender is Border b) b.BorderBrush = (System.Windows.Media.Brush)FindResource("AccentBrush");
        e.Handled = true;
    }

    void GuideRow_DragLeave(object sender, DragEventArgs e)
    {
        if (sender is Border b) b.BorderBrush = (System.Windows.Media.Brush)FindResource("LineBrush");
    }

    void GuideRow_Drop(object sender, DragEventArgs e)
    {
        GuideRow_DragLeave(sender, e);
        if (e.Data.GetData("DingusGuideSource") is GuideSourceItem from && (sender as Border)?.Tag is GuideSourceItem to) GuideMoveTo(from, to);
    }
}
