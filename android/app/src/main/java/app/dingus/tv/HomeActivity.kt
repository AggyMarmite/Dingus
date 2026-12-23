package app.dingus.tv

import android.content.Intent
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.view.View
import android.widget.TextView
import android.view.KeyEvent
import androidx.recyclerview.widget.ConcatAdapter
import androidx.recyclerview.widget.RecyclerView
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.async
import kotlinx.coroutines.launch

/**
 * Home, like the Windows app: a big feature at the top (carry on watching, what's on, new films), then
 * favourite channels, coming up next, tonight's picks, new films and shows. Settings → Lite home page swaps it
 * for a simpler page (a banner and rows) for devices that struggle.
 */
class HomeActivity : BaseActivity(), SideMenu.ToTop {
    private val lite = Store.homeLite
    private var feature: HomeFeature? = null
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main)
    private val handler = Handler(Looper.getMainLooper())
    private lateinit var rows: RecyclerView
    private lateinit var adapter: RowsAdapter
    private lateinit var hero: Hero
    private lateinit var empty: TextView
    private var askedForPlaylist = false
    private var loading = false
    private var focusedOnce = false
    private lateinit var side: SideMenu

    override fun onCreate(savedInstanceState: Bundle?) {
        setTheme(R.style.Theme_Dingus) // (from the launch theme: the logo shown while Dingus starts)
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_home)
        if (savedInstanceState == null) { Intro.play(this); Store.appOpened() }
        SearchIndex.prewarm() // (Search ready before it's opened)
        // Just copied from another Fire TV (Settings → About): say so, once.
        Store.prefsString("movedFrom", "").takeIf { it.isNotEmpty() }?.let { from ->
            Store.putString("movedFrom", "")
            Notice.done("Copied from $from  ·  playlists loading", 6_000)
        }
        rows = findViewById(R.id.rows)
        empty = findViewById(R.id.empty)
        hero = Hero(this, scope)
        adapter = RowsAdapter(this, onFocus = { if (lite) hero.show(it); (it as? Card.Title)?.let { t -> Vod.prefetchSoon(t.kind, t.item) } }, onClick = { open(it) }, onLong = { MyList.toggle(it) { build() } })
        rows.layoutManager = RowsLayoutManager(this, centered = true)
        setUpCentredRows()
        if (lite) rows.adapter = adapter
        else {
            // The big feature scrolls with the rows, as the first item.
            findViewById<View>(R.id.hero).visibility = View.GONE
            val f = HomeFeature(this, scope, findViewById(R.id.homeArt))
            feature = f
            rows.adapter = ConcatAdapter(f, adapter)
        }
        rows.itemAnimator = null
        if (BuildConfig.DEBUG) window.decorView.viewTreeObserver.addOnGlobalFocusChangeListener { _, n ->
            val id = n?.takeIf { it.id != View.NO_ID }?.let { try { resources.getResourceEntryName(it.id) } catch (_: Exception) { null } }
            val row = n?.let { v -> rows.findContainingItemView(v) }?.let { "row " + rows.getChildAdapterPosition(it) + " " } ?: ""
            Ui.test("home-focus $row${id ?: "?"}")
        }
        rows.setItemViewCacheSize(4)

        // Opening the app straight into Live TV (Settings → Open Dingus on). Home stays underneath for BACK.
        if (savedInstanceState == null && intent?.action == Intent.ACTION_MAIN && Store.startScreen == "live" && Store.playlist != null)
            startActivity(Intent(this, MainActivity::class.java))

        // What Home showed last time, straight away (no loading screen) while the real thing is read in behind it.
        if (Store.playlist != null && Repo.channels.isEmpty()) HomeSnapshot.read(
            action = { ref -> {
                val parts = ref.split(':')
                when (parts.getOrNull(0)) {
                    "ch" -> startActivity(Intent(this, MainActivity::class.java).putExtra(MainActivity.PLAY, ref.substringAfter(':')).putExtra(MainActivity.PLAY_CATEGORY, Repo.ALL))
                    "vod" -> startActivity(Intent(this, DetailActivity::class.java).putExtra(DetailActivity.KIND, parts[1]).putExtra(DetailActivity.ID, ref.substringAfter(':').substringAfter(':')))
                    else -> guide()
                }
            } },
            second = { label -> when (label) {
                "Live TV" -> { { guide() } }
                "Films" -> { { startActivity(Intent(this, BrowseActivity::class.java).putExtra(BrowseActivity.KIND, Vod.MOVIES)) } }
                else -> null
            } },
        )?.let { (slides, out) -> show(slides, out, saved = true); Ui.test("home-from-saved ${out.size}") }

        // Not moved across for the menu: the picture goes right under its floating buttons (the rows are moved instead).
        side = SideMenu(this, SideMenu.Page.HOME, findViewById<View>(android.R.id.content).let { (it as android.view.ViewGroup).getChildAt(0) }, pad = false)
        if (lite) (findViewById<View>(R.id.hero).parent as View).setPaddingRelative(Ui.dp(this, 60), 0, 0, 0)
        else rows.setPaddingRelative(rows.paddingStart + Ui.dp(this, 60), rows.paddingTop, rows.paddingEnd, rows.paddingBottom)
    }

    override fun onResume() {
        super.onResume()
        if (Store.homeLite != lite) { recreate(); return } // switched in Settings
        Ui.test("home-shown")
        Repo.keepGuideFresh()
        Updater.removeListener(showUpdate); Updater.onAvailable(showUpdate); showUpdate()
        bindEpisodePill()
        // (Self-test: hold the loading screen up for a screenshot.)
        if (BuildConfig.DEBUG && intent.getBooleanExtra("dingus_test_loading", false)) {
            intent.removeExtra("dingus_test_loading")
            holdLoadingUntil = System.currentTimeMillis() + 6_000
            loadingText("Getting your channels ready…")
            handler.postDelayed({ hideLoading() }, 6_100)
        }
        // (Self-test: open Check everything for a screenshot.)
        if (BuildConfig.DEBUG && intent.getBooleanExtra("dingus_test_check", false)) {
            intent.removeExtra("dingus_test_check")
            startActivity(Intent(this, CheckActivity::class.java))
        }
        if (PlaylistUpdate.askAfterSwitch) PlaylistUpdate.ask(this)
        side.refresh()
        tick.run()
        if (Store.playlist == null) {
            hideLoading()
            empty.text = Empty.text(this, Empty.TV, "Welcome to Dingus", "Add your playlist to get started.")
            empty.visibility = View.VISIBLE
            adapter.set(emptyList())
            side.open()
            if (!askedForPlaylist) { askedForPlaylist = true; startActivity(Intent(this, AddPlaylistActivity::class.java)) }
            return
        }
        load()
        feature?.start()
        if (System.currentTimeMillis() - Store.updateCheckedAt > 12 * 3600_000L) Updater.check(this, manual = false)
    }

    override fun onPause() {
        super.onPause()
        handler.removeCallbacks(tick)
        feature?.stop()
    }

    override fun dispatchKeyEvent(event: KeyEvent): Boolean {
        lastKey = System.currentTimeMillis()
        if (backHold(event)) return true
        if (event.action == KeyEvent.ACTION_DOWN) feature?.noteKey()
        if (side.onKey(event)) return true
        // UP always goes to the row above: left to itself, focus can skip rows or stay put when the row above has
        // scrolled out of sight.
        if (event.action == KeyEvent.ACTION_DOWN && event.keyCode == KeyEvent.KEYCODE_DPAD_UP) {
            val p = focusedItem()
            if (p == 0) {
                // The update pill sits above the first row: ▲ reaches it.
                listOf(R.id.episodePill, R.id.updatePill).firstNotNullOfOrNull { id -> findViewById<View>(id)?.takeIf { it.visibility == View.VISIBLE && !it.hasFocus() } }?.let { it.requestFocus(); return true }
                return true
            }
            if (p > 0) { focusItem(p - 1); return true }
        }
        // DOWN likewise: onto the next row's first title, not whichever is nearest below.
        if (event.action == KeyEvent.ACTION_DOWN && event.keyCode == KeyEvent.KEYCODE_DPAD_DOWN && RowNav.down(rows, currentFocus)) {
            Ui.test("home-down ${focusedItem()}"); return true
        }
        return super.dispatchKeyEvent(event)
    }

    /**
     * The row you're on sits in the middle of the screen: room below the last row so it can, the other rows
     * dimmed, and a fade under the clock once the feature has scrolled away.
     */
    private fun setUpCentredRows() {
        CentredRows.attach(this, rows)
        val fade = findViewById<View>(R.id.topFade)
        val dim = findViewById<View>(R.id.homeDim)
        val bg = Themes.color(this, R.attr.dBg)
        fade.background = android.graphics.drawable.GradientDrawable(android.graphics.drawable.GradientDrawable.Orientation.TOP_BOTTOM,
            intArrayOf(bg, bg, bg and 0x00FFFFFF))
        fade.visibility = View.VISIBLE; fade.alpha = 0f
        rows.addOnScrollListener(object : RecyclerView.OnScrollListener() {
            // While the list glides, the showcase (big writing, logo, buttons) moves as one ready-drawn picture
            // instead of being drawn again on every frame.
            override fun onScrollStateChanged(rv: RecyclerView, state: Int) {
                if (feature == null || Ui.lite) return
                val v = rv.findViewHolderForAdapterPosition(0)?.itemView ?: return
                val want = if (state == RecyclerView.SCROLL_STATE_IDLE) View.LAYER_TYPE_NONE else View.LAYER_TYPE_HARDWARE
                if (v.layerType != want) v.setLayerType(want, null)
            }
            override fun onScrolled(rv: RecyclerView, dx: Int, dy: Int) {
                val first = rv.getChildAt(0) ?: return
                // The feature (the first item) still showing at the top: no fade needed.
                val featureTop = feature != null && rv.getChildAdapterPosition(first) == 0 && first.top > -Ui.dp(this@HomeActivity, 60)
                // (Shown and hidden by fading, not by taking it out of the layout: that re-laid the whole screen out
                // mid-glide – a stutter going from the showcase to the first row.)
                val fa = if (featureTop || feature == null) 0f else 1f
                if (fade.alpha != fa) fade.alpha = fa
                // The picture behind dims as the feature scrolls away (the rows over it stay easy to read).
                if (feature != null) {
                    val gone = if (rv.getChildAdapterPosition(first) == 0) (-first.top).toFloat() / first.height.coerceAtLeast(1) else 1f
                    dim.alpha = (gone * 0.75f).coerceIn(0f, 0.75f)
                }
            }
        })
    }

    /** BACK steps out: down in the rows → back to the top; at the top → the menu; with the menu open → leave. */
    @Deprecated("Deprecated in Java")
    override fun onBackPressed() {
        when {
            side.isOpen -> super.onBackPressed()
            focusedItem() > 0 -> { focusFirstCard(); Ui.test("home-top") }
            else -> side.open()
        }
    }

    private fun focusedItem() = RowNav.position(rows, currentFocus)
    private fun focusItem(pos: Int) = RowNav.focus(rows, pos)

    override fun onDestroy() { Updater.removeListener(showUpdate); scope.cancel(); super.onDestroy() }

    /** "Dingus 0.15.24 is ready · OK to update": white when the remote's on it, a soft green dot otherwise. */
    private val showUpdate: () -> Unit = { runOnUiThread { bindUpdatePill() } }
    private fun bindUpdatePill() {
        val v = findViewById<TextView>(R.id.updatePill) ?: return
        val r = Updater.available?.takeIf { Updater.newer(it.version, BuildConfig.VERSION_NAME) }
        if (r == null) { v.visibility = View.GONE; return }
        val d = resources.displayMetrics.density
        v.text = "●  Dingus ${r.version} is ready  ·  OK to update"
        v.background = android.graphics.drawable.StateListDrawable().apply {
            addState(intArrayOf(android.R.attr.state_focused), android.graphics.drawable.GradientDrawable().apply { setColor(0xFFFFFFFF.toInt()); cornerRadius = 99 * d })
            addState(intArrayOf(), android.graphics.drawable.GradientDrawable().apply { setColor(0x33FFFFFF); cornerRadius = 99 * d })
        }
        v.setTextColor(android.content.res.ColorStateList(arrayOf(intArrayOf(android.R.attr.state_focused), intArrayOf()), intArrayOf(0xFF0B0E14.toInt(), 0xFFE6EDF3.toInt())))
        v.setOnClickListener { Updater.install(this, r) }
        if (v.visibility != View.VISIBLE) Ui.test("update-pill ${r.version}")
        v.visibility = View.VISIBLE
    }

    private val tick = object : Runnable {
        override fun run() {
            findViewById<TextView?>(R.id.clock)?.text = Ui.time(System.currentTimeMillis())
            keepCurrent()
            handler.postDelayed(this, 60_000L - System.currentTimeMillis() % 60_000L)
        }
    }

    private var minutes = 0
    private var lastKey = 0L

    /**
     * Home left open: what's on now moves along on the channel cards each minute (where they are: nothing's redrawn), and
     * every five minutes, once nobody's pressed anything for two, the rows themselves are worked out again.
     */
    private fun keepCurrent() {
        if (loading || Store.playlist == null) return
        Repo.keepGuideFresh()
        adapter.refreshNow(rows)
        if (++minutes % 5 == 0 && System.currentTimeMillis() - lastKey > 120_000L) { Ui.test("home-kept-current"); build() }
    }

    private val newEps: Map<String, String> get() = Vod.newEpisodes()

    /** "Because you watched …": TMDB's similar titles in your playlist, for the last two watched past halfway. */
    @Volatile private var because: List<Triple<String, String, List<VodItem>>> = emptyList() // (title, kind, similar)

    private fun becauseRows(out: ArrayList<Row>) {
        for ((name, kind, items) in because) if (items.size >= 3) out.add(Row("Because you watched $name", items.map { Card.Title(kind, it) }))
    }

    private fun loadBecause() {
        if (!Vod.available || !TitleLogos.enabled) return
        scope.launch {
            val out = ArrayList<Triple<String, String, List<VodItem>>>()
            for ((kind, id) in Vod.recentlySeen()) {
                if (out.size >= 2) break
                val lib = try { Vod.library(kind) } catch (_: Exception) { continue }
                val m = lib.byId[id] ?: continue
                val list = Tmdb.similar(kind, m, Vod.cachedDetails(kind, id)?.tmdbId)
                if (list.size >= 3) out.add(Triple(Vod.cachedDetails(kind, id)?.title ?: m.name, kind, list))
            }
            if (out.map { b -> b.first to b.third.map { it.id } } != because.map { b -> b.first to b.third.map { it.id } }) { because = out; build() }
            Ui.test("because ${out.size}")
        }
    }

    /** New episodes of shows in My list or being watched: a small pill at the top, and the shows tagged. */
    private fun checkEpisodes() {
        scope.launch { if (Vod.checkNewEpisodes()) build(); bindEpisodePill() }
    }

    private fun bindEpisodePill() {
        val v = findViewById<TextView>(R.id.episodePill) ?: return
        val lib = Vod.cached(Vod.SERIES)
        val (id, ep) = newEps.entries.firstOrNull { lib?.byId?.containsKey(it.key) == true }?.toPair() ?: run { v.visibility = View.GONE; return }
        val show = lib!!.byId[id]!!
        val d = resources.displayMetrics.density
        v.text = "●  New episode of ${show.name}  ·  $ep  ·  OK to watch"
        v.background = android.graphics.drawable.StateListDrawable().apply {
            addState(intArrayOf(android.R.attr.state_focused), android.graphics.drawable.GradientDrawable().apply { setColor(0xFFFFFFFF.toInt()); cornerRadius = 99 * d })
            addState(intArrayOf(), android.graphics.drawable.GradientDrawable().apply { setColor(0x33FFFFFF); cornerRadius = 99 * d })
        }
        v.setTextColor(android.content.res.ColorStateList(arrayOf(intArrayOf(android.R.attr.state_focused), intArrayOf()), intArrayOf(0xFF0B0E14.toInt(), 0xFFE6EDF3.toInt())))
        v.setOnClickListener { openTitle(Vod.SERIES, show) }
        if (v.visibility != View.VISIBLE) Ui.test("episode-pill ${show.name}")
        v.visibility = View.VISIBLE
    }

    /** TMDB's trending films and shows today, and the top films, that are in your playlist (Charts). */
    private fun chartRows(out: ArrayList<Row>) {
        Charts.cached(Charts.TOP, Vod.MOVIES).takeIf { it.size >= 5 }?.let { out.add(Row("Top films", it.take(24).map { m -> Card.Title(Vod.MOVIES, m) })) }
    }

    /** Trending films and TV shows, under Continue watching and My list: up to 10 each, then "View all". */
    private fun trendingRows(out: ArrayList<Row>) {
        for ((kind, name) in listOf(Vod.MOVIES to "Trending films", Vod.SERIES to "Trending TV shows")) {
            val items = Vod.trending(kind).takeIf { it.size >= 3 } ?: continue
            out.add(Row(name, items.take(10).map { m -> Card.Title(kind, m) } +
                (if (items.size > 10) listOf(Card.SeeAll(kind, Vod.TRENDING, "Trending")) else emptyList())))
        }
    }

    /** Looks up TMDB's charts when they're due, then builds Home again with them. */
    private fun loadCharts() {
        if (!Charts.enabled || !Vod.available) return
        val due = listOf(Charts.TRENDING to Vod.MOVIES, Charts.TRENDING to Vod.SERIES, Charts.TOP to Vod.MOVIES).filter { (l, k) -> Charts.stale(l, k) }
        if (due.isEmpty()) return
        scope.launch { due.forEach { (l, k) -> Charts.load(l, k) }; build(); slideDetails() }
    }

    /** The showcase's trending films and show get their plot, genre and picture (looked up once, then kept). */
    private fun slideDetails() {
        if (!Vod.available) return
        // The shows you're part-way through: their episodes fetched quietly in the background, one at a time, so
        // opening one is instant (the provider can take a while over a show's episodes).
        scope.launch {
            kotlinx.coroutines.delay(4_000)
            val lib = Vod.cached(Vod.SERIES) ?: return@launch
            val shows = kotlinx.coroutines.withContext(Dispatchers.Default) { Vod.continueList(Vod.SERIES, lib).take(5) }
            for (m in shows) try { Vod.details(Vod.SERIES, m) } catch (_: Exception) {}
        }
        scope.launch {
            // (Matching the charts to the library is worked out off the main thread.)
            val missing = kotlinx.coroutines.withContext(Dispatchers.Default) {
                val want = Vod.trending(Vod.MOVIES).take(2).map { Vod.MOVIES to it } + Vod.trending(Vod.SERIES).take(1).map { Vod.SERIES to it }
                want.filter { (k, m) -> Vod.cachedDetails(k, m.id) == null }
            }
            if (missing.isEmpty()) return@launch
            for ((k, m) in missing) try { Ratings.find(k, m, Vod.details(k, m).tmdbId) } catch (_: Exception) {}
            build()
        }
    }

    /** Channels and guide from the saved copy (refreshed when old), films and shows if the playlist has them. */
    private fun load() {
        if (loading) { build(); return }
        loading = true
        scope.launch {
            try {
                // What's saved on the device first – no network needed, so Home fills in straight away – and the
                // saved guide just after, so the rows don't wait for a big one.
                if (Repo.channels.isEmpty() && Repo.loadSavedChannels()) build()
                // The saved guide and saved films/shows are read side by side.
                val reads = listOf(
                    async { if (!Repo.hasGuide && Repo.channels.isNotEmpty()) Repo.loadSavedGuide() },
                    async { if (Vod.available) for (k in listOf(Vod.MOVIES, Vod.SERIES)) Vod.loadSaved(k) },
                )
                reads.forEach { it.await() }
                build()
                loadCharts()
                slideDetails()
                loadBecause()
                checkEpisodes()
                // The guide's channel logos, ready before Live TV is opened (at the size the guide draws them).
                Logos.prefetch(Repo.channelsIn(Repo.ALL).take(150).map { it.logo }, GuideGrid.logoHeight(this@HomeActivity))
                Vpn.startup() // "connect when Dingus starts": before anything goes online
                val p = Store.playlist ?: return@launch
                if (Repo.channels.isEmpty()) {
                    loadingText("Loading your channels…")
                    Notice.working("Updating playlist & TV guide…")
                    var tries = 0
                    while (true) {
                        try { Repo.refreshChannels(p); break } catch (e: kotlinx.coroutines.CancellationException) { throw e } catch (e: Exception) {
                            // The network may not be up yet (just after waking): try again a few times by itself.
                            if (++tries > 4) {
                                // Given up: never left behind the logo – the message, and the menu and Settings to hand.
                                hideLoading(force = true)
                                empty.text = Empty.text(this@HomeActivity, Empty.OFFLINE, "Couldn't load your playlist", "${Net.friendly(e)}\n\nPress ◀ for the menu: Settings → About → Check everything can help.")
                                empty.visibility = View.VISIBLE; Notice.clear(); return@launch
                            }
                            loadingText("Waiting for the network…")
                            kotlinx.coroutines.delay(3_000L * tries)
                        }
                    }
                    build()
                    Background.scope.launch {
                        try { Repo.refreshGuide(); Notice.updateDone("Playlist & TV guide updated") }
                        catch (e: Exception) { Notice.updateDone("Playlist updated  ·  TV guide: ${Net.friendly(e)}", 6_000) }
                    }.join()
                    build()
                } else if (Store.takeOpenRefresh() || Store.refreshDue) {
                    PlaylistUpdate.start()?.join() // (carries on if you leave Home meanwhile)
                    build()
                }
                if (Vod.available) {
                    for (k in listOf(Vod.MOVIES, Vod.SERIES)) try { Vod.library(k) } catch (_: Exception) {}
                    build()
                }
            } finally { loading = false; build() }
        }
    }

    private var buildJob: kotlinx.coroutines.Job? = null

    /** Works the rows out off the main thread (so moving around stays smooth), then shows them; the latest call wins. */
    private fun build() {
        buildJob?.cancel()
        buildJob = scope.launch {
            val (slides, out) = kotlinx.coroutines.withContext(Dispatchers.Default) { if (lite) computeLite() else computeFull() }
            show(slides, out)
        }
    }

    /** The Dingus loading screen (logo, spinner, what's happening) while the playlist's read or loaded. */
    /**
     * The loading screen always has a way out: a Settings button (focused, so OK goes there; BACK too). Without it, a
     * playlist whose server is down left you stuck behind the logo until Dingus was forced to close.
     */
    private fun loadingWayOut(v: View) {
        val box = v as? android.view.ViewGroup ?: return
        if (box.findViewWithTag<View>("wayOut") != null) return
        val d = resources.displayMetrics.density
        val b = TextView(this).apply {
            tag = "wayOut"
            text = "⚙   Settings"
            textSize = 16f; setTypeface(typeface, android.graphics.Typeface.BOLD)
            setTextColor(resources.getColorStateList(R.color.pill_text, theme))
            background = getDrawable(R.drawable.pill_btn_bg)
            setPadding((26 * d).toInt(), (12 * d).toInt(), (26 * d).toInt(), (12 * d).toInt())
            isFocusable = true; isClickable = true
            // Only OK does anything here: the arrows mustn't wander onto Home hidden behind the loading screen.
            setOnKeyListener { _, code, _ -> code == android.view.KeyEvent.KEYCODE_DPAD_LEFT || code == android.view.KeyEvent.KEYCODE_DPAD_RIGHT || code == android.view.KeyEvent.KEYCODE_DPAD_UP || code == android.view.KeyEvent.KEYCODE_DPAD_DOWN }
            setOnClickListener { Ui.test("loading-settings"); startActivity(Intent(this@HomeActivity, SettingsActivity::class.java)) }
        }
        box.addView(b, android.widget.FrameLayout.LayoutParams(-2, -2, android.view.Gravity.BOTTOM or android.view.Gravity.CENTER_HORIZONTAL).apply { bottomMargin = (56 * d).toInt() })
        b.post { b.requestFocus() }
    }

    private fun loadingText(t: String) {
        val v = findViewById<View>(R.id.loadingScreen) ?: return
        loadingWayOut(v)
        // Over everything, the menu included (nothing to pick while it loads).
        val root = findViewById<android.view.ViewGroup>(android.R.id.content)
        if (v.parent !== root) {
            (v.parent as? android.view.ViewGroup)?.removeView(v)
            root.addView(v, android.view.ViewGroup.LayoutParams(-1, -1))
            val accent = Themes.color(this, R.attr.dAccent)
            v.findViewById<View>(R.id.loadingGlow)?.background = android.graphics.drawable.GradientDrawable().apply {
                gradientType = android.graphics.drawable.GradientDrawable.RADIAL_GRADIENT
                colors = intArrayOf((accent and 0x00FFFFFF) or (0x38 shl 24), (accent and 0x00FFFFFF) or (0x0E shl 24), 0)
                gradientRadius = resources.displayMetrics.widthPixels * 0.45f
                setGradientCenter(0.5f, 0.4f)
            }
        } else root.bringChildToFront(v)
        v.visibility = View.VISIBLE
        findViewById<TextView>(R.id.loadingText)?.text = t
    }

    private var holdLoadingUntil = 0L

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent); setIntent(intent)
        // Home from the side menu: back to the top (the showcase), not wherever it was left.
        if (intent.getBooleanExtra(SideMenu.ToTop.EXTRA, false)) { intent.removeExtra(SideMenu.ToTop.EXTRA); toTop() }
    }

    override fun toTop() { focusFirstCard(); Ui.test("home-to-top") }

    private fun hideLoading(force: Boolean = false) {
        if (!force && System.currentTimeMillis() < holdLoadingUntil) return
        val v = findViewById<View>(R.id.loadingScreen) ?: return
        if (v.visibility != View.VISIBLE) return
        Ui.test("home-loading-done")
        // The Settings button had the focus: hand it to Home, or the remote would do nothing.
        val had = v.findFocus() != null
        v.findViewWithTag<View>("wayOut")?.let { b -> b.isFocusable = false; (b.parent as? android.view.ViewGroup)?.removeView(b) }
        if (had) focusFirstCard()
        if (Ui.lite) { v.visibility = View.GONE; Ui.test("home-loading-gone"); return }
        v.animate().alpha(0f).setDuration(250).withEndAction { v.visibility = View.GONE; v.alpha = 1f; Ui.test("home-loading-gone") }.start()
    }

    /** A slide with a title logo and a proper background picture. */
    private fun isRich(s: Slide): Boolean {
        val (k, m) = s.title_ ?: return false
        if (TitleLogos.cached(k, m) == null) return false
        return TitleLogos.cachedBackdrop(k, m) != null || Vod.cachedDetails(k, m.id)?.backdrop != null
    }

    /** Slides whose logo or background hasn't been looked up yet. */
    @Volatile private var unknownSlides: List<Pair<String, VodItem>> = emptyList()
    private val triedSlides = HashSet<String>()

    private fun lookUpSlides() {
        if (!TitleLogos.enabled) return
        val todo = unknownSlides.filter { (k, m) -> triedSlides.add("$k:${m.id}:${m.name}") }
        if (todo.isEmpty()) return
        scope.launch {
            for ((k, m) in todo) try { TitleLogos.find(k, m, Vod.cachedDetails(k, m.id)?.tmdbId) } catch (_: Exception) {}
            // Couldn't be looked up (no internet, say – it isn't remembered as "none"): tried again in a few minutes,
            // not never.
            val failed = todo.filter { (k, m) -> !TitleLogos.knowsLogo(k, m) }.map { (k, m) -> "$k:${m.id}:${m.name}" }
            if (failed.isNotEmpty()) scope.launch { kotlinx.coroutines.delay(5 * 60_000L); triedSlides.removeAll(failed.toSet()) }
            build()
        }
    }

    private fun show(slides: List<Slide>, out: List<Row>, saved: Boolean = false) {
        // Keep a copy for next time (once everything's loaded).
        if (!saved && !loading && (slides.isNotEmpty() || out.isNotEmpty()))
            Background.scope.launch(Dispatchers.IO) { HomeSnapshot.save(slides, out) }
        if (!lite) { feature?.set(slides); if (!saved) lookUpSlides() }
        adapter.set(out)
        val nothing = out.isEmpty() && slides.isEmpty()
        if (!nothing || !loading) hideLoading()
        empty.visibility = if (nothing && Repo.channels.isEmpty() && !loading) View.VISIBLE else View.GONE
        Ui.test(if (lite) "home rows ${out.size}" else "home rows ${out.size} slides ${slides.size}")
        if (!focusedOnce && (slides.isNotEmpty() || out.isNotEmpty())) { focusedOnce = true; focusFirstCard() }
    }

    private fun computeLite(): Pair<List<Slide>, List<Row>> {
        val out = ArrayList<Row>()
        val cont = ArrayList<Card>()
        Vod.cached(Vod.MOVIES)?.let { lib ->
            for (m in Vod.continueList(Vod.MOVIES, lib)) {
                val pos = Vod.position(m.id) ?: continue
                cont.add(Card.Title(Vod.MOVIES, m, if (pos.second > 0) pos.first.toFloat() / pos.second else -1f,
                    ((pos.second - pos.first) / 60_000).takeIf { it > 0 }?.let { "$it min left" }))
            }
        }
        Vod.cached(Vod.SERIES)?.let { lib -> Vod.continueList(Vod.SERIES, lib).forEach { cont.add(Card.Title(Vod.SERIES, it, label = if (it.id in newEps) "New episode" else Vod.continueLine(it.id) ?: "Continue", isNew = it.id in newEps)) } }
        // Your own rows first (Continue watching, My list), then what's trending.
        if (cont.isNotEmpty()) out.add(Row("Continue watching", cont.take(20)))
        MyList.row()?.let { r -> out.add(Row(r.title, r.cards.map { c -> if (c is Card.Title && c.kind == Vod.SERIES && c.item.id in newEps) Card.Title(c.kind, c.item, label = "New episode", isNew = true) else c })) }
        trendingRows(out)
        becauseRows(out)
        val favs = Repo.channelsIn(Repo.FAV)
        if (favs.isNotEmpty()) out.add(Row("Favourite channels", favs.take(30).map { Card.Live(it) }))
        val recent = Repo.channelsIn(Repo.RECENT)
        if (recent.isNotEmpty()) out.add(Row("Recently watched", recent.take(20).map { Card.Live(it) }))
        chartRows(out)
        Vod.cached(Vod.MOVIES)?.let { lib -> if (lib.items.isNotEmpty()) out.add(Row("Recently added films", lib.newest.take(24).map { Card.Title(Vod.MOVIES, it) })) }
        Vod.cached(Vod.SERIES)?.let { lib -> if (lib.items.isNotEmpty()) out.add(Row("Recently added TV shows", lib.newest.take(24).map { Card.Title(Vod.SERIES, it) })) }
        // Nothing personal yet: start people off with some channels.
        if (favs.isEmpty() && recent.isEmpty() && Repo.channels.isNotEmpty())
            out.add(1.coerceAtMost(out.size), Row("Channels", Repo.channelsIn(Repo.ALL).take(30).map { Card.Live(it) }))
        return emptyList<Slide>() to HomeRows.arrange(out)
    }

    private fun focusFirstCard() {
        rows.scrollToPosition(0)
        if (!lite) {
            rows.post {
                val v = rows.findViewHolderForAdapterPosition(0)?.itemView?.findViewById<View>(R.id.heroWatch)
                if (v != null) v.requestFocus() else rows.postDelayed({ rows.findViewHolderForAdapterPosition(0)?.itemView?.findViewById<View>(R.id.heroWatch)?.requestFocus() }, 80)
            }
            return
        }
        rows.post {
            val row = rows.findViewHolderForAdapterPosition(0) as? RowsAdapter.H
            val card = row?.list?.getChildAt(0)
            if (card != null) card.requestFocus() else rows.postDelayed({ (rows.findViewHolderForAdapterPosition(0) as? RowsAdapter.H)?.list?.getChildAt(0)?.requestFocus() }, 80)
        }
    }

    private fun open(card: Card) {
        when (card) {
            is Card.Title -> startActivity(Intent(this, DetailActivity::class.java).putExtra(DetailActivity.KIND, card.kind).putExtra(DetailActivity.ID, card.item.id), Motion.from(currentFocus))
            is Card.Live -> {
                val cat = if (Store.isFavourite(card.channel)) Repo.FAV else Repo.ALL
                startActivity(Intent(this, MainActivity::class.java).putExtra(MainActivity.PLAY, card.channel.id).putExtra(MainActivity.PLAY_CATEGORY, cat))
            }
            is Card.Show -> {
                val p = card.programme
                if (p != null && p.start > System.currentTimeMillis()) {
                    // Still to come: set a reminder, or watch the channel now.
                    Reminders.ask(this, card.channel, p, watch = { watch(card.channel) }) { msg -> build(); Notice.done(msg, 2_500) }
                } else watch(card.channel)
            }
            is Card.SeeAll -> startActivity(Intent(this, BrowseActivity::class.java).putExtra(BrowseActivity.KIND, card.kind).putExtra(BrowseActivity.CATEGORY, card.categoryId))
        }
    }

    private fun watch(c: Channel) {
        val cat = if (Store.isFavourite(c)) Repo.FAV else Repo.ALL
        startActivity(Intent(this, MainActivity::class.java).putExtra(MainActivity.PLAY, c.id).putExtra(MainActivity.PLAY_CATEGORY, cat))
    }

    private fun openTitle(kind: String, m: VodItem) =
        startActivity(Intent(this, DetailActivity::class.java).putExtra(DetailActivity.KIND, kind).putExtra(DetailActivity.ID, m.id), Motion.from(currentFocus))

    private fun guide() = startActivity(Intent(this, MainActivity::class.java))

    /** A film or show's details line: genres · year · age rating · ★ score. */
    private fun vodMeta(kind: String, m: VodItem): String {
        val d = Vod.cachedDetails(kind, m.id)
        val r = Ratings.cached(kind, m)
        val score = if (r != null && r.score > 0 && r.votes > 0) "TMDB %d%%".format(Math.round(r.score * 10))
            else (d?.rating?.toFloatOrNull() ?: m.rating).takeIf { it > 0 }?.let { "★ %.1f".format(it) }
        return listOfNotNull(d?.genre?.takeIf { it.isNotBlank() }, (d?.year?.takeIf { it > 0 } ?: m.year).takeIf { it > 0 }?.toString(), r?.age, score).joinToString("  ·  ")
    }

    private fun left(p: Programme, now: Long) = "${(p.stop - now + 59_999) / 60_000} min left"
    private fun until(p: Programme, now: Long): String {
        val mins = (p.start - now + 59_999) / 60_000
        return if (mins < 60) "In $mins min" else Ui.time(p.start)
    }

    /** The full Home: the feature slides, then the rows. */
    private fun computeFull(): Pair<List<Slide>, List<Row>> {
        val now = System.currentTimeMillis()
        val slides = ArrayList<Slide>()
        val out = ArrayList<Row>()
        val favs = Repo.channelsIn(Repo.FAV)
        val recent = Repo.channelsIn(Repo.RECENT)
        val mine = (favs + recent).distinctBy { it.id }

        // Carry on watching: the last channel, and a film or show you're part-way through.
        Store.lastChannel?.let { Repo.channel(it) }?.let { c ->
            val p = Repo.nowNext(c).first
            slides.add(Slide("Carry on watching", p?.title ?: c.name,
                listOfNotNull(c.name, p?.let { Ui.span(it) }, p?.let { left(it, now) }).joinToString("  ·  "), p?.desc,
                p?.let { Ui.progress(it) / 1000f } ?: -1f, watch = { watch(c) }, ref = "ch:${c.id}", second = "Live TV" to { guide() }, title_ = p?.let { TitleLogos.forProgramme(it) }, until = p?.stop ?: 0))
        }
        val cont = ArrayList<Card>()
        Vod.cached(Vod.MOVIES)?.let { lib ->
            for (m in Vod.continueList(Vod.MOVIES, lib)) {
                val pos = Vod.position(m.id) ?: continue
                cont.add(Card.Title(Vod.MOVIES, m, if (pos.second > 0) pos.first.toFloat() / pos.second else -1f,
                    ((pos.second - pos.first) / 60_000).takeIf { it > 0 }?.let { "$it min left" }))
            }
        }
        Vod.cached(Vod.SERIES)?.let { lib -> Vod.continueList(Vod.SERIES, lib).forEach { cont.add(Card.Title(Vod.SERIES, it, label = if (it.id in newEps) "New episode" else Vod.continueLine(it.id) ?: "Continue", isNew = it.id in newEps)) } }
        (cont.firstOrNull() as? Card.Title)?.let { t ->
            slides.add(Slide("Continue watching", t.item.name, vodMeta(t.kind, t.item),
                null, t.progress, Vod.cachedDetails(t.kind, t.item.id)?.backdrop ?: t.item.poster, watch = { openTitle(t.kind, t.item) }, ref = "vod:${t.kind}:${t.item.id}", title_ = t.kind to t.item, primary = "▶   Continue"))
        }

        // What's on your channels now, and next.
        val onNow = mine.mapNotNull { c -> Repo.nowNext(c).first?.let { c to it } }
        onNow.take(2).forEach { (c, p) ->
            if (slides.none { it.title == p.title }) slides.add(Slide("Live now", p.title, "${c.name}  ·  ${Ui.span(p)}  ·  ${left(p, now)}", p.desc,
                Ui.progress(p) / 1000f, watch = { watch(c) }, ref = "ch:${c.id}", second = "Live TV" to { guide() }, title_ = TitleLogos.forProgramme(p), until = p.stop, primary = "▶   Watch live"))
        }

        // Tonight's picks: from your channels first, then the rest (only so many, to stay quick).
        val scan = (mine + Repo.channelsIn(Repo.ALL).take(3000)).distinctBy { it.id }
        val tonight = ArrayList<Pair<Channel, Programme>>()
        val cal = java.util.Calendar.getInstance().apply { set(java.util.Calendar.HOUR_OF_DAY, 18); set(java.util.Calendar.MINUTE, 0) }
        val eveningFrom = maxOf(now, cal.timeInMillis)
        cal.set(java.util.Calendar.HOUR_OF_DAY, 23); cal.set(java.util.Calendar.MINUTE, 59)
        val eveningTo = cal.timeInMillis
        for (c in scan) {
            val (p, _) = Repo.nowNext(c)
            if (tonight.size < 40) {
                // Straight to this evening's programmes (they're in time order) rather than reading the whole day.
                val ps = Repo.programmes(c)
                var lo = 0; var hi = ps.size
                while (lo < hi) { val m = (lo + hi) ushr 1; if (ps[m].start < eveningFrom) lo = m + 1 else hi = m }
                var i = lo
                while (i < ps.size && ps[i].start <= eveningTo) {
                    val q = ps[i]
                    if (q.genre == Genres.SPORT || q.genre == Genres.FILM) { tonight.add(c to q); break }
                    i++
                }
            }
            if (tonight.size >= 40) break
        }
        // Tonight: the first film or sport this evening on your channels (or any).
        tonight.filter { it.second.start > now }.minByOrNull { it.second.start }?.let { (c, q) ->
            if (slides.none { it.title == q.title }) slides.add(Slide("Starts at ${Ui.time(q.start)}", q.title,
                listOfNotNull(c.name, "${Ui.time(q.start)} – ${Ui.time(q.stop)}", Genres.name(q.genre)).joinToString("  ·  "), q.desc,
                watch = { watch(c) }, ref = "ch:${c.id}", title_ = TitleLogos.forProgramme(q), until = q.start, primary = "▶   Watch live",
                second = "🔔   Remind me" to { val on = Reminders.toggle(c, q); Notice.done(if (on) "Reminder set for ${q.title}" else "Reminder removed") }))
        }
        // Trending films and shows (TMDB) that are in your playlist, with their details.
        fun vodSlide(kicker: String, kind: String, m: VodItem) {
            val d = Vod.cachedDetails(kind, m.id)
            slides.add(Slide(kicker, d?.title ?: m.name, vodMeta(kind, m),
                d?.plot, art = d?.backdrop ?: m.poster, watch = { openTitle(kind, m) }, ref = "vod:$kind:${m.id}",
                second = (if (kind == Vod.MOVIES) "Films" else "TV Shows") to { startActivity(Intent(this, BrowseActivity::class.java).putExtra(BrowseActivity.KIND, kind)) }, title_ = kind to m,
                primary = "ⓘ   More info"))
        }
        // (A few more than will show: only the rich ones make it into the showcase.)
        Vod.trending(Vod.MOVIES).take(5).forEach { vodSlide("Trending", Vod.MOVIES, it) }
        Vod.trending(Vod.SERIES).take(3).forEach { vodSlide("Trending", Vod.SERIES, it) }
        if (Vod.trending(Vod.MOVIES).isEmpty()) Vod.cached(Vod.MOVIES)?.newest?.firstOrNull()?.let { m ->
            slides.add(Slide("New film", m.name, listOfNotNull(m.year.takeIf { it > 0 }?.toString(), m.rating.takeIf { it > 0 }?.let { "★ %.1f".format(it) }).joinToString("  ·  "),
                Vod.cachedDetails(Vod.MOVIES, m.id)?.plot, art = m.poster, watch = { openTitle(Vod.MOVIES, m) }, ref = "vod:${Vod.MOVIES}:${m.id}",
                second = "Films" to { startActivity(Intent(this, BrowseActivity::class.java).putExtra(BrowseActivity.KIND, Vod.MOVIES)) }, title_ = Vod.MOVIES to m))
        }
        // Nothing personal yet: something on now to start with.
        if (slides.isEmpty()) Repo.channelsIn(Repo.ALL).firstNotNullOfOrNull { c -> Repo.nowNext(c).first?.let { c to it } }?.let { (c, p) ->
            slides.add(Slide("Live now", p.title, "${c.name}  ·  ${Ui.span(p)}", p.desc, Ui.progress(p) / 1000f, watch = { watch(c) }, ref = "ch:${c.id}", second = "Live TV" to { guide() }, title_ = TitleLogos.forProgramme(p), until = p.stop, primary = "▶   Watch live"))
        }

        // Your own rows first (Continue watching, My list), then what's trending.
        if (cont.isNotEmpty()) out.add(Row("Continue watching", cont.take(20)))
        MyList.row()?.let { r -> out.add(Row(r.title, r.cards.map { c -> if (c is Card.Title && c.kind == Vod.SERIES && c.item.id in newEps) Card.Title(c.kind, c.item, label = "New episode", isNew = true) else c })) }
        trendingRows(out)
        becauseRows(out)
        if (favs.isNotEmpty()) out.add(Row("Favourite channels", favs.take(30).map { c -> Card.Show(c, Repo.nowNext(c).first) }))
        val next = mine.mapNotNull { c -> Repo.nowNext(c).second?.let { Card.Show(c, it, until(it, now)) } }
        if (next.isNotEmpty()) out.add(Row("Coming up next", next.take(20)))
        if (tonight.isNotEmpty()) out.add(Row("Tonight's picks", tonight.sortedBy { it.second.start }.take(20).map { (c, q) ->
            Card.Show(c, q, Ui.time(q.start) + "  ·  " + (Genres.names.firstOrNull { it.first == q.genre }?.second ?: ""))
        }))
        if (recent.isNotEmpty()) out.add(Row("Recently watched", recent.take(20).map { c -> Card.Show(c, Repo.nowNext(c).first) }))
        if (favs.isEmpty() && recent.isEmpty() && Repo.channels.isNotEmpty())
            out.add(Row("Channels", Repo.channelsIn(Repo.ALL).take(30).map { c -> Card.Show(c, Repo.nowNext(c).first) }))
        chartRows(out)
        Vod.cached(Vod.MOVIES)?.let { lib -> if (lib.items.isNotEmpty()) out.add(Row("Recently added films", lib.newest.take(24).map { Card.Title(Vod.MOVIES, it) })) }
        Vod.cached(Vod.SERIES)?.let { lib -> if (lib.items.isNotEmpty()) out.add(Row("Recently added TV shows", lib.newest.take(24).map { Card.Title(Vod.SERIES, it) })) }

        // Only rich slides in the showcase: a title logo and a proper background picture. Ones not looked up yet are
        // looked up in the background (then Home's built again); until any are ready, the best there is.
        unknownSlides = slides.mapNotNull { it.title_ }.filter { (k, m) -> !TitleLogos.knowsBackdrop(k, m) || TitleLogos.cached(k, m) == null && !TitleLogos.knowsLogo(k, m) }
        val rich = slides.filter { isRich(it) }
        return (if (rich.isNotEmpty()) rich else slides).take(8) to HomeRows.arrange(out)
    }
}
