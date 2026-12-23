package app.dingus.tv

import kotlinx.coroutines.launch
import android.content.Context
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.ImageView
import android.widget.ProgressBar
import android.widget.TextView
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.RecyclerView

/** Something shown as a card in a row on Home or in Films / TV Shows. */
sealed class Card {
    class Title(val kind: String, val item: VodItem, val progress: Float = -1f, val label: String? = null, val isNew: Boolean = false) : Card()
    class Live(val channel: Channel) : Card()
    /** A programme on a channel: what's on now (with progress) or coming up ([label] e.g. "In 30 min", "20:45"). */
    class Show(val channel: Channel, val programme: Programme?, val label: String? = null) : Card()
    class SeeAll(val kind: String, val categoryId: String, val name: String, val chip: Boolean = false) : Card()

    /** What the card shows, to tell whether a row really changed. */
    fun sig(): String = when (this) {
        is Title -> "t${item.id}|${(progress * 100).toInt()}|$label|$isNew"
        is Live -> "l${channel.id}"
        is Show -> "s${channel.id}|${programme?.start}|$label"
        is SeeAll -> "a$categoryId|$name"
    }
}

class Row(val title: String, val cards: List<Card>)

/** My list: films and shows saved by hand (held OK on a poster, or the button on the details page). */
object MyList {
    /** The row on Home (both kinds), or on Films / TV Shows (just that kind, when [kind] is given). */
    fun row(kind: String? = null): Row? {
        val libs = listOfNotNull(Vod.cached(Vod.MOVIES)?.let { Vod.MOVIES to it }, Vod.cached(Vod.SERIES)?.let { Vod.SERIES to it }).toMap()
        val items = Vod.myList(libs).filter { kind == null || it.first == kind }
        return if (items.isEmpty()) null else Row("My list", items.take(30).map { (kind, m) -> Card.Title(kind, m) })
    }

    /** Adds or removes a film or show; [redo] rebuilds what's on screen. */
    fun toggle(card: Card, redo: () -> Unit): Boolean {
        val t = card as? Card.Title ?: return false
        val on = !Vod.inMyList(t.kind, t.item.id)
        Vod.setInMyList(t.kind, t.item.id, on)
        Ui.test("my-list ${t.item.name} $on")
        Notice.done(if (on) "Added to My list" else "Removed from My list", 2_500)
        redo()
        return true
    }
}

/**
 * Rows of cards, Netflix-style: one vertical list of rows, each a horizontal list. The rows share one pool of
 * card views, and a row remembers where you'd scrolled to, so it's smooth on a Fire Stick.
 */
class RowsAdapter(
    private val ctx: Context,
    private val onFocus: (Card) -> Unit,
    private val onClick: (Card) -> Unit,
    /** Held OK on a film or show: true when it dealt with it (so the click doesn't also open it). */
    private val onLong: (Card) -> Boolean = { false },
) : RecyclerView.Adapter<RowsAdapter.H>() {
    var rows: List<Row> = emptyList(); private set
    private val pool = RecyclerView.RecycledViewPool().apply { setMaxRecycledViews(0, 24); setMaxRecycledViews(1, 16) }
    private val scroll = HashMap<String, Int>()
    /** Each kind of row's height (by the kinds of card in it), once it's been laid out the first time. */
    private val heights = HashMap<String, Int>()
    private val d = ctx.resources.displayMetrics.density

    fun set(list: List<Row>) {
        // (Self-test: who asked for the rows again.)
        if (BuildConfig.DEBUG) Ui.test("rows-set ${Throwable().stackTrace.drop(1).firstOrNull { it.className.startsWith("app.dingus") && !it.className.contains("RowsAdapter") }?.let { "${it.fileName}:${it.lineNumber}" }}")
        val old = rows
        val same = list.size == old.size && list.indices.all { list[it].title == old[it].title }
        rows = list
        if (!same) { notifyDataSetChanged(); return }
        // Only redraw the rows whose cards changed: redrawing a row under the remote can move the highlight.
        for (i in list.indices) {
            val a = old[i].cards; val b = list[i].cards
            if (a.size != b.size || a.indices.any { a[it].sig() != b[it].sig() }) notifyItemChanged(i)
        }
    }

    /** The channel cards on screen brought up to date (the programme on now, its picture and bar), each where it is. */
    fun refreshNow(list: RecyclerView) {
        for (i in 0 until list.childCount) {
            val h = list.getChildViewHolder(list.getChildAt(i)) as? H ?: continue
            val cards = h.cards ?: continue
            for (j in 0 until h.list.childCount) {
                val c = h.list.getChildViewHolder(h.list.getChildAt(j))
                val at = c.bindingAdapterPosition
                if (at in cards.cards.indices && (cards.cards[at] is Card.Live || cards.cards[at] is Card.Show)) cards.redo(c, at)
            }
        }
    }

    class H(v: View) : RecyclerView.ViewHolder(v) {
        val title: TextView = v.findViewById(R.id.rowTitle)
        val list: RecyclerView = v.findViewById(R.id.rowList)
        var cards: CardsAdapter? = null
        var key = ""
    }

    override fun getItemCount() = rows.size

    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): H {
        val h = H(LayoutInflater.from(ctx).inflate(R.layout.item_row, parent, false))
        h.list.layoutManager = RowLayoutManager(ctx)
        h.list.setRecycledViewPool(pool)
        h.list.itemAnimator = null
        h.list.setHasFixedSize(true)
        val cards = CardsAdapter()
        h.cards = cards
        h.list.adapter = cards
        return h
    }

    override fun onBindViewHolder(h: H, position: Int) {
        val row = rows[position]
        if (BuildConfig.DEBUG) Ui.test("row-bind ${row.title}")
        if (h.key.isNotEmpty()) (h.list.layoutManager as LinearLayoutManager).findFirstVisibleItemPosition().let { if (it >= 0) scroll[h.key] = it }
        h.key = row.title
        h.title.text = row.title
        h.cards?.wide = wideRow(row.title)
        h.cards?.set(row.cards)
        h.list.scrollToPosition(scroll[row.title] ?: 0)
        // The row's height, fixed once known for its kind of cards. Left to size itself, the row laid its cards out
        // again every time the screen was measured – and drew them again each time: the posters flickered, and
        // scrolling stuttered, even with nothing moving.
        val kind = h.cards?.let { c -> (0 until c.itemCount).map { c.getItemViewType(it) }.distinct().sorted().joinToString(",") } ?: ""
        val known = heights[kind]
        val lp = h.list.layoutParams
        val want = known ?: ViewGroup.LayoutParams.WRAP_CONTENT
        if (lp.height != want) { lp.height = want; h.list.layoutParams = lp }
        if (known == null) h.list.post {
            if (h.key == row.title && h.list.height > 0 && heights[kind] == null) {
                heights[kind] = h.list.height
                h.list.layoutParams = h.list.layoutParams.apply { height = h.list.height }
            }
        }
    }

    /** Continue watching: wide cards (a still from the episode you're on, or the film's background picture, with its logo, where you are and a progress bar); every other row uses posters. */
    private fun wideRow(title: String) = !Ui.lite && title.startsWith("Continue watching")

    // (Self-test: cards being drawn again, summed up every half second – a screen sitting still should draw none.)
    private var binds = 0
    private val bindLog = Runnable { Ui.test("card-binds $binds"); binds = 0 }
    private var stackAt = 0L
    private fun countBind() {
        if (binds++ == 0) android.os.Handler(android.os.Looper.getMainLooper()).postDelayed(bindLog, 500)
        // (Every few seconds, where a draw-again came from – the frames between Android's and ours.)
        val now = System.currentTimeMillis()
        if (now - stackAt > 3_000) {
            stackAt = now
            Ui.test("card-bind-from " + Throwable().stackTrace.drop(1).take(40).joinToString(" < ") { "${it.className.substringAfterLast('.')}.${it.methodName}:${it.lineNumber}" })
        }
    }

    /** Pictures and logos not known yet: looked up once each in the background, then the card's drawn again. */
    private val asked = HashSet<String>()
    private fun lookUp(kind: String, item: VodItem, redraw: () -> Unit) {
        if (!TitleLogos.enabled || !asked.add("$kind:${item.id}:${item.name}")) return
        Background.scope.launch {
            try { TitleLogos.find(kind, item, Vod.cachedDetails(kind, item.id)?.tmdbId) } catch (_: Exception) {}
            android.os.Handler(android.os.Looper.getMainLooper()).post(redraw)
        }
    }

    inner class CardsAdapter : RecyclerView.Adapter<CardsAdapter.C>() {
        var wide = false
        var cards: List<Card> = emptyList()
        fun set(list: List<Card>) { cards = list; notifyDataSetChanged() }

        inner class C(v: View) : RecyclerView.ViewHolder(v) {
            val poster: ImageView? = v.findViewById(R.id.poster)
            val fallback: TextView? = v.findViewById(R.id.fallback)
            val title: TextView? = v.findViewById(R.id.title)
            val meta: TextView? = v.findViewById(R.id.meta)
            val progress: ProgressBar? = v.findViewById(R.id.progress)
            val badge: TextView? = v.findViewById(R.id.badge)
            val newBadge: TextView? = v.findViewById(R.id.newBadge)
            val art: ImageView? = v.findViewById(R.id.art)
            val cornerLogo: ImageView? = v.findViewById(R.id.cornerLogo)
            val liveTag: View? = v.findViewById(R.id.liveTag)
            val titleArt: ImageView? = v.findViewById(R.id.titleArt)
            val titleText: TextView? = v.findViewById(R.id.titleText)
        }

        @Suppress("UNCHECKED_CAST")
        fun redo(c: RecyclerView.ViewHolder, at: Int) = onBindViewHolder(c as CardsAdapter.C, at)

        override fun getItemCount() = cards.size
        override fun getItemViewType(position: Int) = when (cards[position]) { is Card.Title -> if (wide) 4 else 0; is Card.Live, is Card.Show -> 1; is Card.SeeAll -> if ((cards[position] as Card.SeeAll).chip) 3 else 2 }

        override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): C {
            val layout = when (viewType) { 0 -> R.layout.item_poster_row; 4 -> R.layout.item_wide_card; 1 -> R.layout.item_channel_card; 3 -> R.layout.item_category_chip; else -> R.layout.item_see_all }
            val v = LayoutInflater.from(ctx).inflate(layout, parent, false)
            val c = C(v)
            // Card views are shared between rows, so always look the card up in the row it's in now
            // (not the row that first made the view) – otherwise it can show and open another row's title.
            fun card(): Card? = (c.bindingAdapter as? CardsAdapter)?.cards?.getOrNull(c.bindingAdapterPosition)
            v.setOnClickListener { card()?.let(onClick) }
            v.setOnLongClickListener { card()?.let(onLong) ?: false }
            // ▶ on the last card of a row stays there (it doesn't drop to the row below).
            v.setOnKeyListener { _, code, ev ->
                code == android.view.KeyEvent.KEYCODE_DPAD_RIGHT && ev.action == android.view.KeyEvent.ACTION_DOWN &&
                    c.bindingAdapterPosition >= 0 && c.bindingAdapterPosition == ((c.bindingAdapter as? CardsAdapter)?.cards?.size ?: 0) - 1
            }
            v.setOnFocusChangeListener { view, has ->
                Ui.grow(view, has)
                // Artwork-tinted page: the poster's colour behind the rows and round the highlight – only once the
                // highlight has stopped on a card (working it out and redrawing the whole page on every step of a
                // held-down button is what made Home lag).
                Tint.glow(view, null, false)
                if (has && card() is Card.Title) Tint.settle(view) {
                    val tint = Tint.colourOf(c.poster) ?: return@settle
                    Tint.glow(view, tint, true)
                    (ctx as? android.app.Activity)?.let { Tint.to(it, tint) }
                }
                if (has) {
                    card()?.let(onFocus)
                    // Film and show logos for the next few titles, so they're ready as you move along.
                    (c.bindingAdapter as? CardsAdapter)?.let { TitleLogos.lookAhead(it.cards, c.bindingAdapterPosition) }
                }
            }
            return c
        }

        /** A wide card's picture (the episode's still, or the background picture) and the title's logo (or its name). */
        private fun wideArt(c: C, card: Card.Title) {
            val m = card.item
            val det = Vod.cachedDetails(card.kind, m.id)
            val still = if (card.kind == Vod.SERIES) card.label?.let { l ->
                Regex("""S(\d+)\s*E(\d+)""").find(l)?.let { r -> det?.episodes?.firstOrNull { it.season == r.groupValues[1].toInt() && it.number == r.groupValues[2].toInt() }?.image?.takeIf { it.isNotBlank() } }
            } else null
            val bg = still ?: TitleLogos.cachedBackdrop(card.kind, m) ?: det?.backdrop
            c.poster?.let { Posters.load(it, bg ?: m.poster, (164 * d).toInt(), c.fallback, wide = bg != null) }
            val logo = TitleLogos.cached(card.kind, m)
            c.titleText?.text = m.name
            c.titleText?.visibility = if (logo == null) View.VISIBLE else View.GONE
            c.titleArt?.visibility = if (logo == null) View.GONE else View.VISIBLE
            if (logo != null) Logos.load(c.titleArt!!, logo, (52 * d).toInt(), null, wide = true)
        }

        override fun onBindViewHolder(c: C, position: Int) {
            if (BuildConfig.DEBUG) countBind()
            when (val card = cards[position]) {
                is Card.Title -> {
                    val m = card.item
                    c.title?.text = m.name
                    c.fallback?.text = m.name
                    c.meta?.text = card.label ?: listOfNotNull(m.year.takeIf { it > 0 }?.toString(), m.rating.takeIf { it > 0 }?.let { "★ %.1f".format(it) }).joinToString("   ")
                    if (c.titleArt != null) {
                        c.itemView.tag = card
                        wideArt(c, card)
                        // Once its picture and logo are found, they're put on this card where it is – not by redrawing
                        // the card, which reset its highlight (the lift went, so moving along looked like a jump).
                        if (!TitleLogos.knowsBackdrop(card.kind, m)) lookUp(card.kind, m) { if (c.itemView.tag === card) wideArt(c, card) }
                    } else c.poster?.let { Posters.load(it, m.poster, (164 * d).toInt(), c.fallback) }
                    c.progress?.apply {
                        visibility = if (card.progress >= 0) View.VISIBLE else View.GONE
                        progress = (card.progress * 1000).toInt()
                    }
                    c.badge?.visibility = if (card.kind == Vod.MOVIES && Vod.watched(m.id)) View.VISIBLE else View.GONE
                    c.newBadge?.visibility = if (card.isNew || Upcoming.isArrived(card.kind, m)) View.VISIBLE else View.GONE
                }
                is Card.Live -> {
                    val ch = card.channel
                    val now = Repo.nowNext(ch).first
                    c.title?.text = (if (Store.showNumbers && ch.number > 0) "${ch.number}  " else "") + ch.name
                    c.meta?.text = now?.title ?: ""
                    c.fallback?.text = Ui.initials(ch.name)
                    // The programme's own picture when there is one (the logo small in the corner), else the logo.
                    val t = now?.let { TitleLogos.forProgramme(it) }
                    val pic = t?.let { TitleLogos.cachedBackdrop(it.first, it.second) }
                    if (pic != null && c.art != null && !Ui.lite) {
                        c.art.visibility = View.VISIBLE; c.poster?.visibility = View.INVISIBLE; c.fallback?.visibility = View.GONE
                        Posters.load(c.art, pic, (117 * d).toInt(), null, wide = true)
                        c.cornerLogo?.let { cl -> cl.visibility = if (ch.logo.isNullOrBlank()) View.GONE else View.VISIBLE; Logos.load(cl, ch.logo, (20 * d).toInt()) }
                    } else {
                        c.art?.visibility = View.GONE; c.cornerLogo?.visibility = View.GONE; c.poster?.visibility = View.VISIBLE
                        c.poster?.let { Logos.load(it, ch.logo, (76 * d).toInt(), c.fallback) }
                        if (t != null && !TitleLogos.knowsBackdrop(t.first, t.second)) lookUp(t.first, t.second) { if (position < cards.size && cards[position] === card) notifyItemChanged(position) }
                    }
                    c.liveTag?.visibility = if (now != null) View.VISIBLE else View.GONE
                    c.progress?.apply {
                        visibility = if (now != null) View.VISIBLE else View.GONE
                        if (now != null) progress = Ui.progress(now)
                    }
                }
                is Card.Show -> {
                    val ch = card.channel
                    val p = card.programme
                    c.title?.text = p?.title ?: ch.name
                    c.meta?.text = listOfNotNull(ch.name, card.label).joinToString("  ·  ")
                    c.fallback?.text = Ui.initials(ch.name)
                    // The programme's own picture when there is one (the logo small in the corner), else the logo.
                    val t = p?.let { TitleLogos.forProgramme(it) }
                    val pic = t?.let { TitleLogos.cachedBackdrop(it.first, it.second) }
                    if (pic != null && c.art != null && !Ui.lite) {
                        c.art.visibility = View.VISIBLE; c.poster?.visibility = View.INVISIBLE; c.fallback?.visibility = View.GONE
                        Posters.load(c.art, pic, (117 * d).toInt(), null, wide = true)
                        c.cornerLogo?.let { cl -> cl.visibility = if (ch.logo.isNullOrBlank()) View.GONE else View.VISIBLE; Logos.load(cl, ch.logo, (20 * d).toInt()) }
                    } else {
                        c.art?.visibility = View.GONE; c.cornerLogo?.visibility = View.GONE; c.poster?.visibility = View.VISIBLE
                        c.poster?.let { Logos.load(it, ch.logo, (76 * d).toInt(), c.fallback) }
                        if (t != null && !TitleLogos.knowsBackdrop(t.first, t.second)) lookUp(t.first, t.second) { if (position < cards.size && cards[position] === card) notifyItemChanged(position) }
                    }
                    val now = System.currentTimeMillis()
                    c.liveTag?.visibility = if (p != null && p.start <= now && now < p.stop) View.VISIBLE else View.GONE
                    c.progress?.apply {
                        val on = p != null && p.start <= now && now < p.stop
                        visibility = if (on) View.VISIBLE else View.GONE
                        if (on) progress = Ui.progress(p!!)
                    }
                }
                is Card.SeeAll -> if (card.chip) (c.itemView as TextView).text = card.name
            }
        }
    }
}

/**
 * The vertical list of rows: the row you're on moves to the top (title and all), like Netflix – or, [centered],
 * to the middle of the screen (Home), with the rows either side peeking in. A big feature (Home's) always goes to
 * the top.
 */
class RowsLayoutManager(ctx: Context, private val centered: Boolean = false) : LinearLayoutManager(ctx) {
    init { initialPrefetchItemCount = 3 }
    // The list of rows always fills its space, so it needn't lay its rows out just to be measured. (It did: and
    // measured without a height, it laid out every row in the list – drawing every card again, over and over,
    // each time the screen was measured. That was the flicker, and the stutter.)
    override fun isAutoMeasureEnabled() = false
    private var rv: RecyclerView? = null
    override fun onAttachedToWindow(view: RecyclerView) { super.onAttachedToWindow(view); rv = view }
    override fun onDetachedFromWindow(view: RecyclerView, recycler: RecyclerView.Recycler) { super.onDetachedFromWindow(view, recycler); rv = null }

    // The rows just above and below are kept ready, so UP glides back to the row above as DOWN glides on (without
    // it, the row above had gone and moving back up to it jumped).
    override fun calculateExtraLayoutSpace(state: RecyclerView.State, extraLayoutSpace: IntArray) {
        val e = height / 2; extraLayoutSpace[0] = e; extraLayoutSpace[1] = e
    }

    override fun scrollVerticallyBy(dy: Int, recycler: RecyclerView.Recycler, state: RecyclerView.State): Int {
        val done = super.scrollVerticallyBy(dy, recycler, state)
        if (BuildConfig.DEBUG && kotlin.math.abs(done) > height / 6 && rv?.scrollState != RecyclerView.SCROLL_STATE_SETTLING) Ui.test("scroll-jump rows $done")
        return done
    }

    override fun requestChildRectangleOnScreen(parent: RecyclerView, child: View, rect: android.graphics.Rect, immediate: Boolean, focusedChildVisible: Boolean): Boolean {
        val dy = when {
            !centered || child.findViewById<View>(R.id.heroWatch) != null -> child.top - parent.paddingTop
            // The first row under Home's feature: up to the top (its title level with the clock), so the feature
            // goes right off rather than half of it staying above.
            isJustAfterFeature(parent, child) -> child.top - (16 * parent.resources.displayMetrics.density).toInt()
            else -> (child.top + child.height / 2) - parent.height / 2
        }
        if (dy == 0) return false
        Scrolling.by(parent, 0, dy, immediate)
        return true
    }

    private fun isJustAfterFeature(parent: RecyclerView, child: View): Boolean {
        val pos = parent.getChildAdapterPosition(child)
        if (pos != 1) return false
        return parent.findViewHolderForAdapterPosition(0)?.itemView?.findViewById<View>(R.id.heroWatch) != null ||
            (parent.adapter is androidx.recyclerview.widget.ConcatAdapter) // (the feature may be scrolled away, unbound)
    }
}

/** Rows kept centred ([RowsLayoutManager] centered): room below the last row so it can be, and the other rows dimmed. */
object CentredRows {
    fun attach(a: android.app.Activity, rows: RecyclerView) {
        rows.post { rows.setPadding(rows.paddingLeft, rows.paddingTop, rows.paddingRight, rows.height / 2) }
        // A dimmed row is kept as a ready-made picture (a hardware layer): see-through drawn that way costs next to
        // nothing as the rows glide. (Drawn the ordinary way, each dimmed row was painted off-screen and blended
        // again on every frame of the glide – too much for a Fire Stick, so going down Home wasn't smooth.)
        fun layer(item: View, on: Boolean) {
            val t = if (on) View.LAYER_TYPE_HARDWARE else View.LAYER_TYPE_NONE
            if (item.layerType != t) item.setLayerType(t, null)
        }
        fun dim(item: View, animate: Boolean) {
            if (item.findViewById<View>(R.id.heroWatch) != null) { item.alpha = 1f; return }
            val f = a.currentFocus
            val holder = f?.let { rows.findContainingItemView(it) }
            val a1 = if (holder == null || holder === item) 1f else 0.45f
            if (item.alpha == a1) { layer(item, a1 < 1f); return }
            item.animate().cancel()
            // (Only once it's settled: a picture is cut at the row's edges, and while the highlight's leaving or
            // arriving, its lifted card still reaches past them.)
            layer(item, false)
            if (animate && !Ui.lite) item.animate().alpha(a1).setDuration(160).withEndAction { layer(item, item.alpha < 1f) }.start()
            else { item.alpha = a1; layer(item, a1 < 1f) }
        }
        a.window.decorView.viewTreeObserver.addOnGlobalFocusChangeListener { _, _ ->
            for (i in 0 until rows.childCount) dim(rows.getChildAt(i), true)
        }
        rows.addOnChildAttachStateChangeListener(object : RecyclerView.OnChildAttachStateChangeListener {
            override fun onChildViewAttachedToWindow(v: View) = dim(v, false)
            override fun onChildViewDetachedFromWindow(v: View) { v.animate().cancel(); v.alpha = 1f; layer(v, false) }
        })
    }
}

/**
 * UP in a list of rows goes to the row above, every time. Left to itself, focus search can skip rows or stay put
 * when the row above has scrolled out of sight.
 */
object RowNav {
    /** The adapter position of the row (or Home's feature) holding [focus], or -1 when it's not in [rows]. */
    fun position(rows: RecyclerView, focus: View?): Int {
        val item = focus?.let { rows.findContainingItemView(it) } ?: return -1
        return rows.getChildAdapterPosition(item)
    }

    private fun target(rows: RecyclerView, pos: Int): View? {
        val v = rows.findViewHolderForAdapterPosition(pos)?.itemView ?: return null
        v.findViewById<View>(R.id.heroWatch)?.let { return it }
        val list = (rows.getChildViewHolder(v) as? RowsAdapter.H)?.list ?: return null
        // The title in the row's first place (the ones before it peek in at the edge).
        val edge = list.paddingLeft - 8 * rows.resources.displayMetrics.density
        // (The leftmost of them: the list's children aren't necessarily in order.)
        var best: View? = null
        for (i in 0 until list.childCount) { val c = list.getChildAt(i); if (c.left >= edge && c.isFocusable && (best == null || c.left < best.left)) best = c }
        return best ?: list.getChildAt(0)
    }

    /** (Self-test: which title in the row the highlight landed on – 0 is the first.) */
    private fun landed(rows: RecyclerView, pos: Int, v: View) {
        if (!BuildConfig.DEBUG) return
        val list = v.parent as? RecyclerView ?: return
        Ui.test("row-land $pos title ${list.getChildAdapterPosition(v)}")
    }

    fun focus(rows: RecyclerView, pos: Int) {
        target(rows, pos)?.let { if (it.requestFocus()) { landed(rows, pos, it); return } }
        if (Ui.lite) {
            rows.scrollToPosition(pos)
            rows.post { if (target(rows, pos)?.requestFocus() != true) rows.postDelayed({ target(rows, pos)?.requestFocus() }, 80) }
            return
        }
        // The row above has scrolled out of sight: glide back up to it (as going down does), then move onto it.
        var done = false
        fun land() { if (!done) { done = true; target(rows, pos)?.let { if (it.requestFocus()) landed(rows, pos, it) } } }
        rows.addOnScrollListener(object : RecyclerView.OnScrollListener() {
            override fun onScrollStateChanged(rv: RecyclerView, state: Int) {
                if (state == RecyclerView.SCROLL_STATE_IDLE) { rv.removeOnScrollListener(this); land() }
            }
        })
        rows.smoothScrollToPosition(pos)
        rows.postDelayed({ land() }, 700) // (in case it didn't need to move)
    }

    /** Handles DOWN when the focus is in a row: always onto the next row's first title (never the one nearest). */
    fun down(rows: RecyclerView, focus: View?): Boolean {
        val p = position(rows, focus)
        if (p < 0) return false
        if (p + 1 >= (rows.adapter?.itemCount ?: 0)) return true // (the last row: stay put)
        focus(rows, p + 1); return true
    }

    /** Handles UP when the focus is in a row below the first; true when it did. */
    fun up(rows: RecyclerView, focus: View?): Boolean {
        val p = position(rows, focus)
        if (p <= 0) return false
        focus(rows, p - 1); return true
    }
}

/**
 * Scrolling a list to the highlight, smoothly: a short eased glide for a single press; while a button's held down (a
 * glide still going when the next step comes) it goes straight there, so the list keeps up instead of stuttering.
 */
object Scrolling {
    private val ease = Motion.glide
    fun by(rv: RecyclerView, dx: Int, dy: Int, immediate: Boolean = false) {
        if (immediate || Ui.lite) { rv.stopScroll(); rv.scrollBy(dx, dy) }
        // Already gliding (the button pressed again, or held): carry on from where it is, a little quicker, rather
        // than jumping – the jump is what made quick presses look jerky.
        else rv.smoothScrollBy(dx, dy, ease, if (rv.scrollState == RecyclerView.SCROLL_STATE_SETTLING) 170 else 300)
    }
}

/**
 * Horizontal rows: the highlighted title always sits in the first place in the row, and the titles
 * glide left and right underneath it. (Room at the end lets even the last title reach that place.)
 */
class RowLayoutManager(ctx: Context) : LinearLayoutManager(ctx, HORIZONTAL, false) {
    init { initialPrefetchItemCount = 6 }
    private var rv: RecyclerView? = null
    override fun onAttachedToWindow(view: RecyclerView) { super.onAttachedToWindow(view); rv = view }
    override fun onDetachedFromWindow(view: RecyclerView, recycler: RecyclerView.Recycler) { super.onDetachedFromWindow(view, recycler); rv = null }

    // The next few titles off the edge are kept ready, so moving onto one glides there. (Without them, ▶ off the
    // edge had nothing to move to yet and the row jumped – while ◀, onto titles already made, glided.)
    override fun calculateExtraLayoutSpace(state: RecyclerView.State, extraLayoutSpace: IntArray) {
        val e = width / 2; extraLayoutSpace[0] = e; extraLayoutSpace[1] = e
    }

    // Room at the end, so the last title can reach the first place too. Worked out once (and again only if the row's
    // width changes): working it out after every layout set off a loop near the end of a row – the row flickered.
    private var roomFor = -1
    override fun onLayoutCompleted(state: RecyclerView.State?) {
        super.onLayoutCompleted(state)
        val v = rv ?: return
        if (v.width <= 0 || v.width == roomFor) return
        val first = getChildAt(0) ?: return
        val lp = first.layoutParams as? RecyclerView.LayoutParams
        val card = first.width + (lp?.leftMargin ?: 0) + (lp?.rightMargin ?: 0)
        if (card <= 0) return
        roomFor = v.width
        val room = (v.width - v.paddingLeft - card).coerceAtLeast(v.paddingLeft)
        if (v.paddingRight != room) v.post { v.setPadding(v.paddingLeft, v.paddingTop, room, v.paddingBottom) }
    }

    override fun scrollHorizontallyBy(dx: Int, recycler: RecyclerView.Recycler, state: RecyclerView.State): Int {
        val done = super.scrollHorizontallyBy(dx, recycler, state)
        // (Self-test: a big step in one go, not gliding, is a jump.)
        if (BuildConfig.DEBUG && kotlin.math.abs(done) > width / 6 && rv?.scrollState != RecyclerView.SCROLL_STATE_SETTLING) Ui.test("scroll-jump row $done")
        return done
    }

    override fun requestChildRectangleOnScreen(parent: RecyclerView, child: View, rect: android.graphics.Rect, immediate: Boolean, focusedChildVisible: Boolean): Boolean {
        val lp = child.layoutParams as? RecyclerView.LayoutParams
        val dx = child.left - (lp?.leftMargin ?: 0) - parent.paddingLeft
        if (dx == 0) return false
        Scrolling.by(parent, dx, 0, immediate)
        return true
    }
}
