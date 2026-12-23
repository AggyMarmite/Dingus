package app.dingus.tv

import org.json.JSONObject

/**
 * Works out which playlist entries are the same channel ("UK: Channel One", "UK: Channel One HD",
 * "UK: Channel One FHD (Backup)") so the guide shows them as one row, and orders the versions best-first for
 * playing and for trying another when one fails. Same rules as the desktop app.
 */
object Merge {
    private val countryRx = Regex("""^\s*(?:\[\s*([a-z]{2,3})\s*]|\|\s*([a-z]{2,3})\s*\||([a-z]{2,3})\s*[:|]|([A-Z]{2,3})\s+-\s+)""", RegexOption.IGNORE_CASE)
    private val backupRx = Regex("""\b(?:(?:backups?|back\s*up|bkp|b/u|alt(?:ernative)?|reserve|mirror|feed\s*\d|server\s*\d|link\s*\d)(?![a-z])|\(\s*\d\s*\))""", RegexOption.IGNORE_CASE)
    private val uhdRx = Regex("""\b(?:uhd|4k|2160p?|ultra\s*hd)\b|ᵁᴴᴰ""", RegexOption.IGNORE_CASE)
    private val fhdRx = Regex("""\b(?:fhd|1080[pi]?|full\s*hd)\b|ᶠᴴᴰ""", RegexOption.IGNORE_CASE)
    private val sdRx = Regex("""\b(?:sd|576[pi]?|480p?|lq|low)\b""", RegexOption.IGNORE_CASE)

    private val keys = java.util.concurrent.ConcurrentHashMap<String, String>()

    /** Forget worked-out keys (the channel list changed). */
    fun clear() = keys.clear()

    /** Same key = same channel; empty = never merged. Worked out once per channel name. */
    // (By the name the playlist gives it: one you've renamed is still the same channel as its other versions.)
    fun key(c: Channel): String = Repo.playlistName(c).let { n -> keys.getOrPut(n) { computeKey(n) } }

    private fun computeKey(name: String): String {
        val m = countryRx.find(name)
        val country = m?.groupValues?.drop(1)?.firstOrNull { it.isNotEmpty() }?.lowercase() ?: ""
        val core = Guide.norm(backupRx.replace(name, " "))
        return if (core.length < 2) "" else "$country|$core"
    }

    /** 4 = 4K, 3 = 1080p, 2 = HD/unknown, 1 = SD. */
    fun rank(c: Channel): Int = when {
        uhdRx.containsMatchIn(c.name) -> 4
        fhdRx.containsMatchIn(c.name) -> 3
        sdRx.containsMatchIn(c.name) -> 1
        else -> 2
    }

    fun isBackup(c: Channel) = backupRx.containsMatchIn(c.name)

    // ------------------------------------------------------------------ picture quality, as measured
    private val fpsRx = Regex("""\b(50|60)\s*fps\b""", RegexOption.IGNORE_CASE)
    @Volatile private var measured: MutableMap<String, Pair<Int, Int>>? = null

    private fun measuredMap(): MutableMap<String, Pair<Int, Int>> = measured ?: synchronized(this) {
        measured ?: java.util.concurrent.ConcurrentHashMap<String, Pair<Int, Int>>().also { m ->
            try {
                val o = JSONObject(Store.prefsString("chanQuality", "{}"))
                o.keys().forEach { k -> val a = o.getString(k).split(','); m[k] = a[0].toInt() to a[1].toInt() }
            } catch (_: Exception) {}
            measured = m
        }
    }

    /** What a channel actually played at (lines and frames a second), noted while watching. */
    fun record(c: Channel, height: Int, fps: Int) {
        if (height <= 0) return
        val m = measuredMap()
        val f = if (fps > 1) fps else (m[c.id]?.second ?: 0)
        if (m[c.id] == height to f) return
        m[c.id] = height to f
        try { Store.putString("chanQuality", JSONObject(m.mapValues { "${it.value.first},${it.value.second}" }).toString()) } catch (_: Exception) {}
    }

    /**
     * How good a version's picture is: its measured resolution and frame rate once it's been played, otherwise
     * what its name says (4K, FHD, HD, SD; 50/60 fps).
     */
    fun quality(c: Channel): Int {
        measuredMap()[c.id]?.let { (h, f) -> return h * 100 + (if (f > 1) minOf(f, 60) else nameFps(c)) }
        val h = when (rank(c)) { 4 -> 2160; 3 -> 1080; 1 -> 576; else -> 720 }
        return h * 100 + nameFps(c)
    }

    /** "1080p 50fps" once played, otherwise what its name says ("FHD"), or "Backup". */
    fun qualityText(c: Channel): String {
        measuredMap()[c.id]?.let { (h, f) -> return "${h}p" + (if (f > 1) " ${f}fps" else "") }
        if (isBackup(c)) return "Backup"
        return when (rank(c)) { 4 -> "4K"; 3 -> "FHD"; 1 -> "SD"; else -> "HD" }
    }

    private fun nameFps(c: Channel) = fpsRx.find(c.name)?.groupValues?.get(1)?.toInt() ?: 25

    /** Versions in the order to try: main before backup, best picture (resolution, then frame rate) first, otherwise playlist order. */
    fun order(versions: List<Channel>): List<Channel> =
        versions.withIndex().sortedWith(compareBy({ if (isBackup(it.value)) 1 else 0 }, { -quality(it.value) }, { it.index })).map { it.value }

    /** A list with each channel's versions folded into one entry (the best version), in the list's order. */
    fun fold(list: List<Channel>): List<Channel> {
        if (list.size < 2) return list
        val groups = LinkedHashMap<String, MutableList<Channel>>()
        var solo = 0
        for (c in list) {
            val k = key(c).ifEmpty { "\u0000${solo++}" }
            groups.getOrPut(k) { ArrayList(1) }.add(c)
        }
        if (groups.size == list.size) return list
        return groups.values.map { if (it.size == 1) it[0] else order(it)[0] }
    }
}

/** Colour-codes programmes by the guide's genre (sport, film, news, kids, factual, entertainment). */
object Genres {
    const val NONE: Byte = 0
    const val SPORT: Byte = 1
    const val FILM: Byte = 2
    const val NEWS: Byte = 3
    const val KIDS: Byte = 4
    const val FACTUAL: Byte = 5
    const val ENTERTAINMENT: Byte = 6

    fun of(category: String): Byte {
        val g = category.lowercase()
        fun has(vararg w: String) = w.any { g.contains(it) }
        return when {
            has("sport", "football", "soccer", "racing", "motor", "f1", "cricket", "rugby", "golf", "tennis", "boxing", "darts", "snooker", "nfl", "nba", "ufc", "wrestling") -> SPORT
            has("film", "movie", "cinema") -> FILM
            has("news", "current affairs", "weather", "politic", "business") -> NEWS
            has("kid", "child", "animation", "cartoon", "family") -> KIDS
            has("documentar", "factual", "nature", "history", "science", "educat", "travel") -> FACTUAL
            has("entertain", "drama", "comedy", "soap", "reality", "series", "show", "music", "talk", "game") -> ENTERTAINMENT
            else -> NONE
        }
    }

    /** "Film", "Sport" … for the showcase (null when the guide doesn't say). */
    fun name(g: Byte): String? = when (g) { SPORT -> "Sport"; FILM -> "Film"; NEWS -> "News"; KIDS -> "Kids"; FACTUAL -> "Factual"; ENTERTAINMENT -> "Entertainment"; else -> null }

    fun color(g: Byte): Int = when (g) {
        SPORT -> 0xFF22C55E.toInt()
        FILM -> 0xFFA855F7.toInt()
        NEWS -> 0xFF3B82F6.toInt()
        KIDS -> 0xFFF59E0B.toInt()
        FACTUAL -> 0xFF14B8A6.toInt()
        ENTERTAINMENT -> 0xFFEC4899.toInt()
        else -> 0
    }

    val names = listOf(SPORT to "Sport", FILM to "Films", NEWS to "News", KIDS to "Kids", FACTUAL to "Factual", ENTERTAINMENT to "Entertainment")
}

/** Your own changes to channels: a new name, a different number, or hidden. Kept per playlist. */
object ChannelEdits {
    class Edit(val name: String?, val number: Int?, val hidden: Boolean)

    @Volatile private var cache: Map<String, Edit>? = null
    @Volatile private var cacheFor = ""

    fun all(): Map<String, Edit> {
        val id = Store.activeId
        cache?.let { if (cacheFor == id) return it }
        val m = HashMap<String, Edit>()
        try {
            val o = JSONObject(Store.channelEditsJson)
            for (k in o.keys()) {
                val e = o.getJSONObject(k)
                m[k] = Edit(e.optString("n").ifEmpty { null }, if (e.has("#")) e.getInt("#") else null, e.optBoolean("h"))
            }
        } catch (_: Exception) {}
        cache = m; cacheFor = id
        return m
    }

    fun set(channelId: String, e: Edit?) {
        val m = HashMap(all())
        if (e == null || (e.name == null && e.number == null && !e.hidden)) m.remove(channelId) else m[channelId] = e
        val o = JSONObject()
        for ((k, v) in m) o.put(k, JSONObject().apply {
            v.name?.let { put("n", it) }; v.number?.let { put("#", it) }; if (v.hidden) put("h", true)
        })
        Store.channelEditsJson = o.toString()
        cache = m
    }

    /**
     * What showing a channel again ([undo]: undoing your changes to it) changes. [versions]: every version of it when
     * duplicates are merged. Hiding or renaming it in the guide does all of them, so that's undone on all of them too –
     * but one you hid by itself (others still show) comes back by itself.
     */
    internal fun restored(edits: Map<String, Edit>, id: String, versions: List<String>, undo: Boolean): Map<String, Edit?> {
        val mine = edits[id] ?: return emptyMap()
        val ids = (versions + id).distinct()
        val allHidden = ids.all { edits[it]?.hidden == true }
        val out = HashMap<String, Edit?>()
        for (v in ids) {
            val e = edits[v] ?: continue
            if (v == id) out[v] = if (undo) null else Edit(e.name, e.number, false)
            else {
                val name = if (undo && e.name == mine.name) null else e.name
                val hidden = e.hidden && !allHidden
                if (name != e.name || hidden != e.hidden) out[v] = Edit(name, e.number, hidden)
            }
        }
        return out
    }

    /** The playlist's channels with your edits applied (hidden ones left out unless [includeHidden]). */
    fun apply(list: List<Channel>, includeHidden: Boolean = false): List<Channel> {
        val edits = all()
        if (edits.isEmpty()) return list
        val out = ArrayList<Channel>(list.size)
        for (c in list) {
            val e = edits[c.id]
            if (e == null) { out.add(c); continue }
            if (e.hidden && !includeHidden) continue
            if (e.name == null && e.number == null) { out.add(c); continue }
            out.add(Channel(c.id, e.name ?: c.name, e.number ?: c.number, c.categoryId, c.playlistLogo, c.epgId, c.url, c.archiveDays).also { it.guideKey = c.guideKey; it.guideLogo = c.guideLogo })
        }
        return out
    }
}
