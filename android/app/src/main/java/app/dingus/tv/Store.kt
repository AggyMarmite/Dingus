package app.dingus.tv

import android.content.Context
import android.content.SharedPreferences
import org.json.JSONArray
import org.json.JSONObject

/** What Dingus remembers: your playlists, favourites, recently watched, settings. Private to the app. */
object Store {
    private lateinit var prefs: SharedPreferences

    fun init(ctx: Context) {
        prefs = ctx.getSharedPreferences("dingus", Context.MODE_PRIVATE)
        // From the one-playlist version: carry favourites etc. over to the first playlist.
        if (prefs.contains("playlist") && !prefs.contains("playlists")) {
            val e = prefs.edit()
            for (n in listOf("favourites", "recent", "last", "lastCategory")) prefs.getString(n, null)?.let { e.putString("${n}_p1", it) }
            prefs.getStringSet("hidden", null)?.let { e.putStringSet("hidden_p1", it) }
            e.apply()
            playlists = playlists
        }
    }

    // ------------------------------------------------------------------ playlists (several; one is in use)

    private fun toJson(p: Playlist) = JSONObject()
        .put("id", p.id).put("name", p.name).put("type", p.type).put("server", p.server).put("user", p.user)
        .put("pass", p.pass).put("m3uUrl", p.m3uUrl).put("epgUrl", p.epgUrl).put("providerGuide", p.useProviderGuide).put("backups", p.backups)

    private fun fromJson(o: JSONObject) = Playlist(
        o.optString("name"), o.optString("type"), o.optString("server"), o.optString("user"),
        o.optString("pass"), o.optString("m3uUrl"), o.optString("epgUrl"), o.optString("id").ifEmpty { "p1" },
        o.optBoolean("providerGuide", true), o.optString("backups"),
    )

    @Volatile private var cachedPlaylists: List<Playlist>? = null

    var playlists: List<Playlist>
        get() {
            cachedPlaylists?.let { return it }
            val list = try {
                val raw = prefs.getString("playlists", null)
                if (raw != null) JSONArray(raw).let { a -> (0 until a.length()).map { fromJson(a.getJSONObject(it)) } }
                else prefs.getString("playlist", null)?.let { listOf(fromJson(JSONObject(it)).copy(id = "p1")) } ?: emptyList()
            } catch (e: Exception) { emptyList() }
            cachedPlaylists = list
            return list
        }
        set(v) {
            val a = JSONArray(); v.forEach { a.put(toJson(it)) }
            prefs.edit().putString("playlists", a.toString()).remove("playlist").apply()
            cachedPlaylists = v
        }

    /** The playlist in use. */
    var activeId: String
        get() = prefs.getString("active", null) ?: playlists.firstOrNull()?.id ?: "p1"
        set(v) = prefs.edit().putString("active", v).apply()

    fun newId(): String = "p" + (System.currentTimeMillis() % 100_000_000).toString(36)

    /** The playlist in use. Setting it adds or replaces it (by id); null removes it and moves to another one. */
    var playlist: Playlist?
        get() = playlists.firstOrNull { it.id == activeId } ?: playlists.firstOrNull()
        set(p) {
            if (p == null) {
                val rest = playlists.filter { it.id != activeId }
                playlists = rest
                rest.firstOrNull()?.let { activeId = it.id }
                return
            }
            @Suppress("NAME_SHADOWING") val p = if (p.id.isEmpty()) p.copy(id = newId()) else p
            playlists = if (playlists.any { it.id == p.id }) playlists.map { if (it.id == p.id) p else it } else playlists + p
            activeId = p.id
        }

    /** Settings that belong to one playlist (favourites, history…) are stored under its id. */
    private fun k(name: String) = "${name}_$activeId"

    // Read often (the guide draws a star per row), so kept in memory.
    @Volatile private var favCache: List<String>? = null
    @Volatile private var favSet: Set<String> = emptySet()
    @Volatile private var favFor = ""

    var favourites: List<String>
        get() {
            val id = activeId
            favCache?.let { if (favFor == id) return it }
            val list = prefs.getString(k("favourites"), "")!!.split('\n').filter { it.isNotEmpty() }
            favCache = list; favSet = list.toHashSet(); favFor = id
            return list
        }
        set(v) {
            prefs.edit().putString(k("favourites"), v.joinToString("\n")).apply()
            favCache = v; favSet = v.toHashSet(); favFor = activeId
        }

    fun isFavourite(id: String): Boolean { favourites; return favSet.contains(id) }

    /**
     * The same for a channel as the guide shows it: with duplicates merged, a favourite on any of its versions counts –
     * which one is best can change, and the star went with it.
     */
    fun isFavourite(c: Channel): Boolean = isFavourite(c.id) || Repo.versionIds(c).any { favSet.contains(it) }
    fun toggleFavourite(c: Channel): Boolean {
        if (!isFavourite(c)) return toggleFavourite(c.id)
        val mine = Repo.versionIds(c) + c.id
        favourites = favourites.filter { it !in mine }
        return false
    }

    /** Channel ids that have changed (an M3U link's): everything you've set on the old ones moves to the new. */
    fun renameChannelIds(new: Map<String, String>) {
        fun List<String>.now() = map { new[it] ?: it }.distinct()
        favourites = favourites.now(); recent = recent.now()
        lastChannel?.let { l -> new[l]?.let { prefs.edit().putString(k("last"), it).apply() } }
        try {
            val o = JSONObject(channelEditsJson); val out = JSONObject()
            o.keys().forEach { out.put(new[it] ?: it, o.get(it)) }
            channelEditsJson = out.toString()
        } catch (_: Exception) {}
    }

    /** Adds or removes a favourite; true when it's now a favourite. */
    fun toggleFavourite(id: String): Boolean {
        val f = favourites.toMutableList()
        val on = if (f.remove(id)) false else { f.add(id); true }
        favourites = f
        return on
    }

    var recent: List<String>
        get() = prefs.getString(k("recent"), "")!!.split('\n').filter { it.isNotEmpty() }
        set(v) = prefs.edit().putString(k("recent"), v.joinToString("\n")).apply()

    fun noteWatched(id: String) {
        recent = (listOf(id) + recent.filter { it != id }).take(30)
        prefs.edit().putString(k("last"), id).apply()
    }

    val lastChannel: String? get() = prefs.getString(k("last"), null)

    var lastCategory: String?
        get() = prefs.getString(k("lastCategory"), null)
        set(v) = prefs.edit().putString(k("lastCategory"), v).apply()

    var guideLoadedAt: Long
        get() = prefs.getLong(k("guideLoadedAt"), 0)
        set(v) = prefs.edit().putLong(k("guideLoadedAt"), v).apply()

    /** When the channels were last updated (the TV guide now also updates on its own, more often). */
    var channelsLoadedAt: Long
        get() = prefs.getLong(k("channelsLoadedAt"), 0).takeIf { it > 0 } ?: guideLoadedAt
        set(v) = prefs.edit().putLong(k("channelsLoadedAt"), v).apply()

    /** The provider's time zone (Xtream catch-up addresses use it). */
    var serverTimeZone: String?
        get() = prefs.getString(k("serverTz"), null)
        set(v) = prefs.edit().putString(k("serverTz"), v).apply()

    var background: String
        get() = prefs.getString("background", "midnight")!!
        set(v) = prefs.edit().putString("background", v).apply()
    var accent: String
        get() = prefs.getString("accent", "blue")!!
        set(v) = prefs.edit().putString("accent", v).apply()

    /** Switch the TV's refresh rate to suit the video. */
    /** Stream stats kept on screen while watching (≡ → Show stream stats). */
    var statsPinned: Boolean
        get() = prefs.getBoolean("statsPinned", false)
        set(v) = prefs.edit().putBoolean("statsPinned", v).apply()

    var matchFrameRate: Boolean
        get() = prefs.getBoolean("matchFrameRate", true)
        set(v) = prefs.edit().putBoolean("matchFrameRate", v).apply()

    /** Live TV: an HDR channel in full screen switches the TV into HDR. Off, it plays as a normal picture. */
    var matchDynamicRange: Boolean
        get() = prefs.getBoolean("matchDynamicRange", true)
        set(v) = prefs.edit().putBoolean("matchDynamicRange", v).apply()

    /** Live channels from an Xtream login as "ts" (MPEG-TS) or "hls". */
    var streamFormat: String
        get() = prefs.getString("streamFormat", "ts")!!
        set(v) = prefs.edit().putString("streamFormat", v).apply()

    /** Hours of TV guide to keep ahead (less = lighter on memory). */
    var guideHours: Int
        get() = prefs.getInt("guideHours", 24)
        set(v) = prefs.edit().putInt("guideHours", v).apply()

    /** Keep the last 15 minutes of live TV, so it can be paused and rewound. */
    var timeshift: Boolean
        get() = prefs.getBoolean("timeshift", true)
        set(v) = prefs.edit().putBoolean("timeshift", v).apply()

    /** Series reminders: every new showing of a programme on a channel (Reminders). */
    var seriesJson: String
        get() = prefs.getString("seriesReminders", "[]")!!
        set(v) = prefs.edit().putString("seriesReminders", v).apply()

    var remindersJson: String
        get() = prefs.getString("reminders", "[]")!!
        set(v) = prefs.edit().putString("reminders", v).apply()

    /** Show a channel's HD/FHD/backup versions as one row. */
    var mergeChannels: Boolean
        get() = prefs.getBoolean("mergeChannels", false)
        set(v) = prefs.edit().putBoolean("mergeChannels", v).apply()

    /** A coloured stripe on programmes by genre (sport, films, news…). */
    var genreColours: Boolean
        get() = prefs.getBoolean("genreColours", true)
        set(v) = prefs.edit().putBoolean("genreColours", v).apply()

    var channelEditsJson: String
        get() = prefs.getString(k("channelEdits"), "{}")!!
        set(v) = prefs.edit().putString(k("channelEdits"), v).apply()

    /** Your order for categories ("live", "movies", "series"): ids, first first. */
    fun categoryOrder(kind: String): List<String> =
        prefs.getString(k("order_$kind"), "")!!.split('\n').filter { it.isNotEmpty() }
    fun setCategoryOrder(kind: String, ids: List<String>) = prefs.edit().putString(k("order_$kind"), ids.joinToString("\n")).apply()

    /** Categories in your order (ones you haven't moved keep the playlist's order, after the moved ones' places). */
    fun <T> ordered(kind: String, list: List<T>, id: (T) -> String): List<T> {
        val order = categoryOrder(kind)
        if (order.isEmpty()) return list
        val rank = HashMap<String, Int>(order.size * 2).apply { order.forEachIndexed { i, s -> put(s, i) } }
        return list.withIndex().sortedWith(compareBy({ rank[id(it.value)] ?: (order.size + it.index) }, { it.index })).map { it.value }
    }

    /** Move a category one place up or down among [visible] (the list as shown). */
    fun moveCategory(kind: String, visible: List<String>, id: String, by: Int) {
        val every = if (kind == "live") Repo.categories else Vod.cached(kind)?.categories ?: emptyList()
        moved(ordered(kind, every) { it.id }.map { it.id }, visible, id, by)?.let { setCategoryOrder(kind, it) }
    }

    /**
     * [all] the categories with [id] moved past its neighbour among the [visible] ones. Hidden ones keep their places –
     * only the visible ones used to be remembered, so a hidden category came back at the bottom.
     */
    internal fun moved(all: List<String>, visible: List<String>, id: String, by: Int): List<String>? {
        val i = visible.indexOf(id)
        val j = i + by
        if (i < 0 || j < 0 || j >= visible.size) return null
        val l = (if (all.containsAll(visible)) all else visible).toMutableList()
        l.remove(id)
        l.add(l.indexOf(visible[j]) + (if (by > 0) 1 else 0), id)
        return l
    }

    /** Plain settings shared by every playlist (e.g. the VPN). */
    fun prefsString(key: String, def: String): String = prefs.getString(key, def) ?: def
    fun putString(key: String, v: String) = prefs.edit().putString(key, v).apply()

    /** Show channel numbers in the guide and elsewhere. */
    /** Reminders: switch to the channel by itself when the programme starts (if nothing's pressed). Off unless chosen. */
    /** How long before a reminded programme the reminder comes up, in seconds (1 minute unless changed). */
    /** What you've searched for lately (newest first), shown before you type. */
    var recentSearches: List<String>
        get() = prefs.getString("recentSearches", "")!!.split('\n').filter { it.isNotBlank() }
        set(v) = prefs.edit().putString("recentSearches", v.take(8).joinToString("\n")).apply()

    fun addRecentSearch(q: String) {
        val t = q.trim(); if (t.length < 2) return
        recentSearches = listOf(t) + recentSearches.filterNot { it.equals(t, true) }
    }

    /** At the end of an episode, straight on to the next one (Settings → Playback). */
    var autoNext: Boolean
        get() = prefs.getBoolean("autoNext", false)
        set(v) = prefs.edit().putBoolean("autoNext", v).apply()

    /** Merged channels: the version you chose to watch (by merge key → channel id). */
    fun preferredVersion(key: String): String? = prefs.getString("ver_$key", null)
    fun setPreferredVersion(key: String, id: String?) = prefs.edit().apply { if (id == null) remove("ver_$key") else putString("ver_$key", id) }.apply()

    var reminderLead: Int
        get() = prefs.getInt("reminderLead", 60)
        set(v) = prefs.edit().putInt("reminderLead", v).apply()

    var reminderSwitch: Boolean
        get() = prefs.getBoolean("reminderSwitch", false)
        set(v) = prefs.edit().putBoolean("reminderSwitch", v).apply()

    var showNumbers: Boolean
        get() = prefs.getBoolean("showNumbers", false)
        set(v) = prefs.edit().putBoolean("showNumbers", v).apply()

    /** How often channels and the guide update by themselves, in hours. */
    var refreshHours: Int
        get() = prefs.getInt("refreshHours", 24)
        set(v) = prefs.edit().putInt("refreshHours", v).apply()
    /** Update the playlist and guide every time Dingus is opened (as well as every [refreshHours]). */
    var refreshOnOpen: Boolean
        get() = prefs.getBoolean("refreshOnOpen", false)
        set(v) = prefs.edit().putBoolean("refreshOnOpen", v).apply()
    @Volatile private var openRefreshUsed = false
    /** Dingus was just opened (from the Fire TV's home screen): [takeOpenRefresh] says yes once more. */
    fun appOpened() { openRefreshUsed = false }
    /** True once per opening when [refreshOnOpen] is on. */
    fun takeOpenRefresh(): Boolean { if (!refreshOnOpen || openRefreshUsed) return false; openRefreshUsed = true; return true }
    val refreshDue: Boolean get() = System.currentTimeMillis() - minOf(guideLoadedAt, channelsLoadedAt) > refreshHours * 3600_000L

    /** The simpler Home page (for devices that struggle with the full one). */
    var homeLite: Boolean
        get() = prefs.getBoolean("homeLite", false)
        set(v) = prefs.edit().putBoolean("homeLite", v).apply()

    /** The screen Dingus opens on: "home" or "live". */
    var startScreen: String
        get() = prefs.getString("startScreen", "home")!!
        set(v) = prefs.edit().putString("startScreen", v).apply()

    /** Turn subtitles on automatically (in [subtitleLanguage]) when there are some; otherwise they start off. */
    var autoSubtitles: Boolean
        get() = prefs.getBoolean("autoSubtitles", false)
        set(v) = prefs.edit().putBoolean("autoSubtitles", v).apply()
    /** Two-letter language code, e.g. "en". */
    var subtitleLanguage: String
        get() = prefs.getString("subtitleLanguage", java.util.Locale.getDefault().language.ifEmpty { "en" })!!
        set(v) = prefs.edit().putString("subtitleLanguage", v).apply()

    var accountJson: String
        get() = prefs.getString(k("account"), "")!!
        set(v) = prefs.edit().putString(k("account"), v).apply()

    /** Show official title logos for films and shows (when TMDB has one). */
    /** Settings → VPN: reconnect by itself, kill switch, move to a quicker server when streams keep buffering. */
    var vpnReconnect: Boolean
        get() = try { prefs.getBoolean("vpnReconnect", true) } catch (_: Exception) { true }
        set(v) = prefs.edit().putBoolean("vpnReconnect", v).apply()
    var vpnKillSwitch: Boolean
        get() = try { prefs.getBoolean("vpnKillSwitch", false) } catch (_: Exception) { false }
        set(v) = prefs.edit().putBoolean("vpnKillSwitch", v).apply()
    var vpnSwitchSlow: Boolean
        get() = try { prefs.getBoolean("vpnSwitchSlow", true) } catch (_: Exception) { true }
        set(v) = prefs.edit().putBoolean("vpnSwitchSlow", v).apply()
    var vpnLastSpeed: String
        get() = try { prefs.getString("vpnLastSpeed", "")!! } catch (_: Exception) { "" }
        set(v) = prefs.edit().putString("vpnLastSpeed", v).apply()

    /** Settings → Live TV → Remove divider channels ("##### UK #####"). */
    var removeDividers: Boolean
        get() = try { prefs.getBoolean("removeDividers", true) } catch (_: Exception) { true }
        set(v) = prefs.edit().putBoolean("removeDividers", v).apply()

    /** Settings → Live TV → Merge matching categories ("UK| GENERAL" with "UK| GENERAL HEVC"). */
    var mergeCategories: Boolean
        get() = try { prefs.getBoolean("mergeCategories", true) } catch (_: Exception) { true }
        set(v) = prefs.edit().putBoolean("mergeCategories", v).apply()

    /** Settings → Playlist → Channel logo priority: the TV guide's logos before the playlist's. */
    var guideLogosFirst: Boolean
        get() = try { prefs.getBoolean("guideLogosFirst", false) } catch (_: Exception) { false }
        set(v) = prefs.edit().putBoolean("guideLogosFirst", v).apply()

    /** Settings → Look → Text size: "normal", "large" or "larger". */
    var textSize: String
        get() = prefs.getString("textSize", "normal")!!
        set(v) = prefs.edit().putString("textSize", v).apply()
    val textScale: Float get() = try { when (textSize) { "large" -> 1.15f; "larger" -> 1.3f; else -> 1f } } catch (_: Exception) { 1f }

    /** How the VPN shows next to the clock: "shield" or "text" (the word VPN). */
    var vpnIndicator: String
        get() = prefs.getString("vpnIndicator", "shield")!!
        set(v) = prefs.edit().putString("vpnIndicator", v).apply()

    var titleLogos: Boolean
        get() = prefs.getBoolean("titleLogos", true)
        set(v) = prefs.edit().putBoolean("titleLogos", v).apply()

    /** Play the highlighted channel in the small window above the guide. */
    var preview: Boolean
        get() = prefs.getBoolean("preview", true)
        set(v) = prefs.edit().putBoolean("preview", v).apply()

    var updateCheckedAt: Long
        get() = prefs.getLong("updateCheckedAt", 0)
        set(v) = prefs.edit().putLong("updateCheckedAt", v).apply()

    /** Categories you've hidden, as "live:<id>", "movies:<id>" or "series:<id>". */
    var hidden: Set<String>
        get() = prefs.getStringSet(k("hidden"), emptySet())!!.toSet()
        set(v) { prefs.edit().putStringSet(k("hidden"), HashSet(v)).apply(); cachedHidden = null }
    /** Forget per-playlist caches (after switching playlist). */
    fun switched() { cachedHidden = null; favCache = null }
    fun isHidden(key: String) = hiddenCache().contains(key)
    fun setHidden(key: String, on: Boolean) {
        // (A merged Live TV category: each of the playlist's categories in it.)
        val keys = if (key.startsWith("live:")) Repo.mergedMembers(key.substringAfter(':')).map { "live:$it" }.toSet() + key else setOf(key)
        hidden = if (on) hidden + keys else hidden - keys
        cachedHidden = null
        if (key.startsWith("live:")) Repo.hiddenChanged() else Vod.hiddenChanged(key.substringBefore(':'))
    }
    @Volatile private var cachedHidden: Set<String>? = null
    private fun hiddenCache(): Set<String> = cachedHidden ?: hidden.also { cachedHidden = it }
}
