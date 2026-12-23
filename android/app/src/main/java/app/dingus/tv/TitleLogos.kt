package app.dingus.tv

import android.content.Context
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.io.File
import java.net.HttpURLConnection
import java.net.URL
import java.net.URLEncoder

/**
 * Official title logos for films and shows, from TMDB (shown in place of the plain title where there is one).
 * Each title is looked up once and the answer kept on the device; the logo images come from TMDB's image server.
 * Film and show logos from TMDB – this product uses the TMDB API but is not endorsed or certified by TMDB.
 */
object TitleLogos {
    private lateinit var file: File
    private val known = HashMap<String, String>() // key → logo address ("" = none)
    @Volatile private var loaded = false

    fun init(ctx: Context) { file = File(ctx.filesDir, "title-logos.json") }

    /** Your own key from Settings, otherwise the one built in. */
    private val key: String get() = BuildConfig.TMDB_KEY
    val enabled: Boolean get() = key.isNotBlank() && Store.titleLogos

    private fun load() {
        if (loaded) return
        loaded = true
        try { val o = JSONObject(file.readText()); o.keys().forEach { known[it] = o.getString(it) } } catch (_: Exception) {}
        // Once: titles like "NCIS: Los Angeles" were looked up as "Los Angeles" – everything's looked up afresh as it's shown.
        if (!known.containsKey(FRESH)) { known.clear(); known[FRESH] = "" }
    }

    private const val FRESH = "looked up by whole titles"
    private val today: Int get() = (System.currentTimeMillis() / 86_400_000L).toInt()
    /** No logo was found over a week ago: worth another look (a new film gets one later on). */
    private fun due(k: String) = known[k]?.isEmpty() == true && today - (known["t|$k"]?.toIntOrNull() ?: 0) >= 7

    private fun save() {
        try { file.writeText(JSONObject(known as Map<*, *>).toString()) } catch (_: Exception) {}
    }

    private fun keyFor(kind: String, item: VodItem) = "$kind:${Vod.titleId(item)}"

    /** Whether the logo's been looked up (found or not). */
    fun knowsLogo(kind: String, item: VodItem): Boolean = synchronized(known) { load(); keyFor(kind, item).let { k -> current(kind, item) && known.containsKey(k) && !due(k) } }

    /**
     * A title that names its country ("The Office (US)") was looked up before that counted – maybe the wrong one:
     * it's looked up again (once).
     */
    private fun current(kind: String, item: VodItem) = item.country.isEmpty() || known.containsKey("c|${keyFor(kind, item)}")

    /** The logo if it's already known (no network). */
    fun cached(kind: String, item: VodItem): String? = synchronized(known) { load(); if (!current(kind, item)) null else known[keyFor(kind, item)]?.ifEmpty { null } }

    /** Finds the logo: by the provider's TMDB number if it gave one, otherwise by title and year. */
    suspend fun find(kind: String, item: VodItem, tmdbId: String?): String? = withContext(Dispatchers.IO) { findNow(kind, item, tmdbId) }

    private fun findNow(kind: String, item: VodItem, tmdbId: String?): String? {
        if (!enabled) return null
        val k = keyFor(kind, item)
        // (Looked up before backgrounds were kept too: look again, once, to get the background.)
        synchronized(known) { load(); if (known.containsKey("bg|$k") && current(kind, item) && !due(k)) known[k]?.let { return it.ifEmpty { null } } }
        val type = if (kind == Vod.MOVIES) "movie" else "tv"
        var bg: String? = null
        val url = try {
            val id = tmdbId?.takeIf { it.isNotBlank() && it != "0" } ?: search(type, item)
            id?.let { val (l, b) = images(type, it); bg = b; l }
        } catch (e: Exception) { return null } // not remembered: try again another time
        val copy = synchronized(known) { known[k] = url ?: ""; if (url == null) known["t|$k"] = today.toString() else known.remove("t|$k"); known["bg|$k"] = bg ?: ""; if (item.country.isNotEmpty()) known["c|$k"] = ""; HashMap(known) }
        synchronized(this) { try { file.writeText(JSONObject(copy as Map<*, *>).toString()) } catch (_: Exception) {} }
        Ui.test("title-logo ${item.name} ${if (url != null) "found" else "none"}")
        return url
    }

    // ------------------------------------------------------------------ looking ahead

    /** Titles waiting to be looked up ahead of time, newest first (where you are now matters most). */
    private val ahead = java.util.LinkedHashMap<String, Pair<String, VodItem>>()
    private var worker: Thread? = null

    /**
     * You've stopped on [cards][at] in a row: look up the logos of the next few titles (and the one before) in the
     * background, and fetch their pictures, so each one is already there when you move on to it.
     */
    fun lookAhead(cards: List<Card>, at: Int) {
        if (!enabled || at < 0) return
        val near = (at + 1..at + 4).mapNotNull { cards.getOrNull(it) } + listOfNotNull(cards.getOrNull(at - 1))
        val wanted = near.filterIsInstance<Card.Title>().filter { !knowsBackdrop(it.kind, it.item) }
        if (wanted.isEmpty()) return
        synchronized(ahead) {
            for (t in wanted.asReversed()) { val k = keyFor(t.kind, t.item); ahead.remove(k); ahead[k] = t.kind to t.item }
            while (ahead.size > 12) ahead.remove(ahead.keys.first()) // only what's near you now: the oldest go
            if (worker?.isAlive != true) worker = Thread(::work, "title-logos").apply { isDaemon = true; start() }
        }
    }

    private fun work() {
        while (true) {
            val (kind, item) = synchronized(ahead) { ahead.keys.lastOrNull()?.let { ahead.remove(it) } ?: run { worker = null; return } }
            if (knowsBackdrop(kind, item)) continue
            val url = findNow(kind, item, Vod.cachedDetails(kind, item.id)?.tmdbId)
            if (url != null) Logos.prefetch(listOf(url), logoPx)
        }
    }

    /** The height logos are shown at (show() fetches them at this size, so a prefetched one is used as it is). */
    private val logoPx: Int get() = (96 * android.content.res.Resources.getSystem().displayMetrics.density).toInt()

    /** A TMDB look-up (also used for cast and people). */
    fun get(path: String): JSONObject {
        val k = key
        // The short "API key" goes in the address; the long "read access token" in a header. Either works.
        val bearer = k.length > 60
        val u = "https://api.themoviedb.org/3$path" + if (bearer) "" else (if ('?' in path) "&" else "?") + "api_key=$k"
        val c = (URL(u).openConnection() as HttpURLConnection).apply {
            connectTimeout = 10_000; readTimeout = 15_000
            if (bearer) setRequestProperty("Authorization", "Bearer $k")
            setRequestProperty("Accept", "application/json")
        }
        try {
            if (c.responseCode != 200) throw java.io.IOException("TMDB ${c.responseCode}")
            return JSONObject(c.inputStream.use { it.readBytes().toString(Charsets.UTF_8) })
        } finally { c.disconnect() }
    }

    /** The TMDB id of a film or show (from the provider if it says, otherwise a search). */
    fun tmdbIdFor(kind: String, item: VodItem, known: String?): String? =
        known?.takeIf { it.isNotBlank() && it != "0" } ?: search(if (kind == Vod.MOVIES) "movie" else "tv", item)

    internal fun search(type: String, item: VodItem): String? {
        val q = URLEncoder.encode(item.name, "UTF-8")
        val year = if (item.year > 0) (if (type == "movie") "&year=${item.year}" else "&first_air_date_year=${item.year}") else ""
        val results = get("/search/$type?query=$q$year&include_adult=false").optJSONArray("results") ?: return null
        // A TV programme: only a show or film with exactly that name (so "News" doesn't get some other show's logo).
        if (item.id.startsWith("p:")) {
            var named: String? = null
            for (i in 0 until results.length()) {
                val r = results.optJSONObject(i) ?: continue
                val n = r.optString(if (type == "movie") "title" else "name")
                if (!n.equals(item.name, ignoreCase = true)) continue
                val id = r.optString("id").takeIf { it.isNotEmpty() } ?: continue
                if (item.country.isEmpty() || fromCountry(r, item.country)) return id
                if (named == null) named = id // (none from that country: the first with the name)
            }
            return named
        }
        // "The Office (US)": the US one, not whichever came first (TMDB says which countries a show's from).
        if (item.country.isNotEmpty()) for (i in 0 until results.length()) {
            val r = results.optJSONObject(i) ?: continue
            if (fromCountry(r, item.country)) return r.optString("id").takeIf { it.isNotEmpty() }
        }
        return results.optJSONObject(0)?.optString("id")?.takeIf { it.isNotEmpty() }
    }

    private fun fromCountry(r: JSONObject, country: String): Boolean {
        val from = r.optJSONArray("origin_country") ?: return false
        return (0 until from.length()).any { from.optString(it).equals(country, ignoreCase = true) }
    }

    /** A TV programme as something to look a logo up for: films by film, everything else as a TV show. */
    // (Built once: this runs for every programme the guide's highlight passes over.)
    private val prefixRx = Regex("""^(new|live|premiere|repeat)\s*[:\-–]\s*""", RegexOption.IGNORE_CASE)
    private val suffixRx = Regex("""\s*\((?:s\d+|series|season|ep|episode|\d{4}|new|repeat)[^)]*\)\s*$""", RegexOption.IGNORE_CASE)
    private val countryRx = Regex("""\s*[\[(]\s*(?:US|USA|UK|GB|AU|AUS|CA|CAN|NZ|IE|IRL)\s*[\])]\s*$""", RegexOption.IGNORE_CASE)

    fun forProgramme(p: Programme): Pair<String, VodItem>? {
        var t = p.title.trim()
        t = t.replace(prefixRx, "").replace(suffixRx, "")
        // "The Office (US)": that country's version, looked up by its name alone.
        val country = Vod.countryOf(t)
        if (country.isNotEmpty()) t = t.replace(countryRx, "").replace(suffixRx, "")
        t = t.trimEnd('.', '…', ' ')
        if (t.length < 2) return null
        val kind = if (p.genre == Genres.FILM) Vod.MOVIES else Vod.SERIES
        return kind to VodItem("p:" + t.lowercase() + (if (country.isNotEmpty()) "|$country" else ""), t, null, "", 0f, 0, "", 0L, country = country)
    }

    /** The background picture found with the logo (a programme's or film's still, without text where there's one). */
    fun knowsBackdrop(kind: String, item: VodItem): Boolean = synchronized(known) { load(); current(kind, item) && known.containsKey("bg|${keyFor(kind, item)}") && !due(keyFor(kind, item)) }
    fun cachedBackdrop(kind: String, item: VodItem): String? = synchronized(known) { load(); if (!current(kind, item)) null else known["bg|${keyFor(kind, item)}"]?.ifEmpty { null } }

    /** The logo and a background picture, from one look-up. */
    private fun images(type: String, id: String): Pair<String?, String?> {
        val o = get("/$type/$id/images?include_image_language=en,null")
        var bg: JSONObject? = null; var bgScore = -1.0
        val bs = o.optJSONArray("backdrops")
        if (bs != null) for (i in 0 until bs.length()) {
            val b = bs.getJSONObject(i)
            val lang = b.optString("iso_639_1")
            val score = (if (lang.isEmpty() || lang == "null") 10.0 else 0.0) + b.optDouble("vote_average", 0.0)
            if (score > bgScore) { bgScore = score; bg = b }
        }
        val backdrop = bg?.optString("file_path")?.takeIf { it.isNotEmpty() }?.let { "https://image.tmdb.org/t/p/w1280$it" }
        return logo(o) to backdrop
    }

    /** English logo first, then one with no language, best rated; a wide logo works best. */
    private fun logo(o: JSONObject): String? {
        val logos = o.optJSONArray("logos") ?: return null
        var best: JSONObject? = null
        var bestScore = -1.0
        for (i in 0 until logos.length()) {
            val l = logos.getJSONObject(i)
            val lang = l.optString("iso_639_1")
            val score = (if (lang == "en") 10.0 else if (lang.isEmpty() || lang == "null") 5.0 else 0.0) + l.optDouble("vote_average", 0.0) +
                (if (l.optDouble("aspect_ratio", 1.0) >= 1.5) 1.0 else 0.0)
            if (score > bestScore) { bestScore = score; best = l }
        }
        return best?.optString("file_path")?.takeIf { it.isNotEmpty() }?.let { "https://image.tmdb.org/t/p/w500$it" }
    }

    /** Shows the logo in [logo] instead of [title] (the title stays if there isn't one). Logos keep their transparency. */
    fun show(logo: android.widget.ImageView, title: android.view.View, url: String?) {
        if (url == null) { logo.visibility = android.view.View.GONE; logo.setImageDrawable(null); logo.tag = null; title.visibility = android.view.View.VISIBLE; return }
        if (logo.tag == url) return
        logo.visibility = android.view.View.VISIBLE
        Logos.load(logo, url, logoPx, title)
    }
}
