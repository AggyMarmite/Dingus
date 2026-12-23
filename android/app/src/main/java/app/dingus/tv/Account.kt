package app.dingus.tv

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.net.URI

/** Your subscription as the provider reports it: expiry date, connections, status (Xtream panels). */
object Account {
    class Info(val expires: Long, val maxConnections: Int, val activeConnections: Int, val status: String, val checkedAt: Long) {
        /** "Expires 12 Mar 2027 (in 119 days)  ·  2 connections  ·  Active" */
        fun summary(): String {
            val parts = ArrayList<String>()
            parts.add(when {
                expires <= 0 -> "No expiry date"
                expires < System.currentTimeMillis() -> "Expired on ${date(expires)}"
                else -> "Expires ${date(expires)} (in ${((expires - System.currentTimeMillis()) / 86_400_000L) + 1} days)"
            })
            if (maxConnections > 0) parts.add("Active connections $activeConnections/$maxConnections")
            if (status.isNotBlank()) parts.add(status.replaceFirstChar { it.uppercase() })
            return parts.joinToString("  ·  ")
        }
    }

    /** Whether the provider's server answered the last time it was asked (per playlist; null = not asked yet). */
    @Volatile private var online: Pair<String, Boolean>? = null
    @Volatile var lastCheck = 0L; private set
    fun online(p: Playlist?): Boolean? = online?.takeIf { it.first == p?.id }?.second

    /** For the menu, one per line: expiry, connections in use, and whether the server's online. */
    fun lines(i: Info?, p: Playlist?): List<Pair<String, Int>> {
        val out = ArrayList<Pair<String, Int>>()
        if (i != null) {
            out.add(when {
                i.expires <= 0 -> "No expiry date"
                i.expires < System.currentTimeMillis() -> "Expired ${date(i.expires)}"
                else -> "Expires ${date(i.expires)}"
            } to 0)
            // (Only counts from the last few minutes: an older one is whatever was true then – shown as unknown
            // rather than a stale "all in use".)
            val fresh = System.currentTimeMillis() - i.checkedAt < 5 * 60_000L
            if (i.maxConnections > 0) out.add(when {
                !fresh -> "Active connections ?/${i.maxConnections}  ·  couldn't check just now" to 0
                i.activeConnections >= i.maxConnections -> "Active connections ${i.activeConnections}/${i.maxConnections}  ·  all in use" to 0xFFFBBF24.toInt()
                else -> "Active connections ${i.activeConnections}/${i.maxConnections}" to 0
            })
        }
        // (No Online / Offline line: it flickered between the two while everything was working.)
        return out
    }

    /** Asks the provider (subscription, connections in use) – which also says whether the server's online. */
    suspend fun check(p: Playlist): Info? {
        lastCheck = System.currentTimeMillis()
        return try {
            val info = if (login(p) != null) refresh(p) else { ping(p); saved() }
            // Answering isn't enough: channels refused (a blocked VPN location) with nothing playing since is offline.
            online = p.id to !Streams.failing
            Ui.test("account ${info?.activeConnections}/${info?.maxConnections} online")
            info
        } catch (e: Exception) {
            // Not offline when it plainly isn't: the server answered (some answer this account question 404 yet
            // play and list everything fine), or what you're watching is still coming in from it.
            val answered = e.message?.contains("answered 404") == true
            val up = (answered && !Streams.failing) || Streams.flowing
            online = p.id to up
            Ui.test("account ${if (up) "online (check: ${e.message})" else "offline ${e.message}"}")
            if (up) saved() else null
        }
    }

    /** Something started or stopped playing: ask again in a few seconds, so "Active connections" keeps up. */
    /**
     * Something was refused (a channel, a film, the playlist): checks the subscription right now – exactly what
     * Settings → Playlists → your playlist → Check subscription does, which is what got things working again by hand
     * (some providers only let an address play while it has signed in recently). Blocking: call off the main thread.
     */
    fun signInNow() {
        val p = Store.playlist ?: return
        try { kotlinx.coroutines.runBlocking { kotlinx.coroutines.withTimeoutOrNull(15_000) { check(p) } } } catch (_: Throwable) {}
        Ui.test("account signed in after a refusal")
    }

    fun soon() {
        val p = Store.playlist ?: return
        // Twice: providers can take a few seconds to notice a stream has closed.
        Background.scope.launch {
            kotlinx.coroutines.delay(4_000)
            if (System.currentTimeMillis() - lastCheck > 3_000) check(p)
            kotlinx.coroutines.delay(10_000)
            if (System.currentTimeMillis() - lastCheck > 3_000) check(p)
        }
    }

    /** A playlist that isn't from an Xtream panel: is its address answering? */
    private suspend fun ping(p: Playlist) = withContext(Dispatchers.IO) {
        Net.open(p.m3uUrl.trim(), 10_000).use { it.read() }
    }

    private fun date(ms: Long) = java.text.SimpleDateFormat("d MMM yyyy", java.util.Locale.UK).format(java.util.Date(ms))

    fun saved(): Info? = try { read(JSONObject(Store.accountJson.ifEmpty { return null })) } catch (e: Exception) { null }

    private fun read(o: JSONObject) = Info(o.optLong("e"), o.optInt("m"), o.optInt("a"), o.optString("s"), o.optLong("t"))

    /** Why the provider isn't giving this account anything (expired, banned…), or null when it should be. */
    fun refusal(userInfo: JSONObject?): String? {
        val i = read(details(userInfo ?: return null))
        val status = i.status.trim().lowercase()
        val past = i.expires > 0 && i.expires < System.currentTimeMillis()
        if (status == "expired" || past) return "Your subscription has expired" + (if (past) " (${date(i.expires)})" else "") + " – renew it with your provider"
        return if (status == "banned" || status == "disabled") "Your provider says this account is $status" else null
    }

    /** From the "user_info" part of an Xtream login reply. */
    fun remember(userInfo: JSONObject) { Store.accountJson = details(userInfo).toString() }

    private fun details(userInfo: JSONObject): JSONObject {
        val exp = userInfo.optString("exp_date").toLongOrNull()?.takeIf { it in 1L..253_402_300_799L }?.let { it * 1000 } ?: 0L
        return JSONObject().put("e", exp)
            .put("m", userInfo.optString("max_connections").toIntOrNull() ?: 0)
            .put("a", userInfo.optString("active_cons").toIntOrNull() ?: 0)
            .put("s", userInfo.optString("status"))
            .put("t", System.currentTimeMillis())
    }

    /** The panel address and login for a playlist: an Xtream login, or an M3U link from an Xtream panel (get.php?username=…&password=…). */
    private fun login(p: Playlist): Triple<String, String, String>? {
        if (p.type == "xtream") return Triple(Failover.base(p), p.user, p.pass)
        return try {
            val u = URI(p.m3uUrl.trim())
            val q = (u.rawQuery ?: return null).split('&').associate { it.substringBefore('=') to java.net.URLDecoder.decode(it.substringAfter('=', ""), "UTF-8") }
            val user = q["username"] ?: return null
            val pass = q["password"] ?: return null
            Triple("${u.scheme}://${u.authority}", user, pass)
        } catch (e: Exception) { null }
    }

    /** Asks the provider again. Null when the playlist doesn't come from an Xtream panel. */
    suspend fun refresh(p: Playlist): Info? = withContext(Dispatchers.IO) {
        val (base, user, pass) = login(p) ?: return@withContext null
        val auth = "username=${Sources.enc(user)}&password=${Sources.enc(pass)}"
        // Some servers won't answer this question through a VPN (404) while playing everything fine: the panel's other
        // address for the same answer is asked then. (Without either, the connections shown were stale – "all in
        // use" from whenever it last got through – until the VPN was turned off.)
        val text = try { Net.open("$base/player_api.php?$auth", 15_000).use { it.readBytes().toString(Charsets.UTF_8) } }
        catch (e: Exception) {
            try { Net.open("$base/panel_api.php?$auth", 15_000).use { it.readBytes().toString(Charsets.UTF_8) } } catch (_: Exception) { throw e }
        }
        val info = JSONObject(text).optJSONObject("user_info") ?: return@withContext null
        if (Store.playlist?.id == p.id) remember(info) // (not over another playlist's, if you've switched meanwhile)
        read(details(info))
    }
}
