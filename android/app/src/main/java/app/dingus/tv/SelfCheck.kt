package app.dingus.tv

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch

/** (Self-test only: quick checks of things that only go wrong with particular names, lists or releases.) */
internal object SelfCheck {
    fun run(ctx: android.content.Context, server: String) { Background.scope.launch(Dispatchers.IO) {
        fun check(what: String, wrong: () -> String?) {
            val w = try { wrong() } catch (e: Throwable) { e.toString() }
            Ui.test(if (w == null) "selfcheck ok $what" else "selfcheck WRONG $what: $w")
        }
        check("titles") {
            listOf("EN - The Long Journey (2021) 4K" to "The Long Journey", "NCIS: Los Angeles" to "NCIS: Los Angeles", "CSI: Miami" to "CSI: Miami", "SAS: Rogue Heroes" to "SAS: Rogue Heroes",
                "UK| Luther" to "Luther", "UK: Luther" to "Luther", "|EN| Heat" to "Heat", "[EN] Heat (1995)" to "Heat", "Dune: Part Two (2024)" to "Dune: Part Two", "Ant-Man" to "Ant-Man",
                "IT: Chapter Two" to "IT: Chapter Two", "NCIS - Los Angeles" to "NCIS - Los Angeles", "[REC] 2" to "[REC] 2", "4K | Heat" to "Heat", "EN: Dune: Part Two" to "Dune: Part Two")
                .firstOrNull { (a, b) -> Vod.clean(a) != b }?.let { (a, b) -> "“$a” became “${Vod.clean(a)}”, not “$b”" }
        }
        check("specials last") {
            fun e(s: Int, n: Int) = Episode("$s-$n", "", s, n, "mp4", null, null, null)
            val l = arrayListOf(e(0, 1), e(2, 1), e(1, 2), e(1, 1)); Vod.inOrder(l)
            l.joinToString(" ") { it.id }.takeIf { it != "1-1 1-2 2-1 0-1" }
        }
        check("moving a category") {
            val all = listOf("a", "h1", "b", "h2", "c")
            val down = Store.moved(all, listOf("a", "b", "c"), "a", 1); val up = Store.moved(all, listOf("a", "b", "c"), "c", -1)
            if (down != listOf("h1", "b", "a", "h2", "c")) "down: $down" else if (up != listOf("a", "h1", "c", "b", "h2")) "up: $up"
            else if (Store.moved(all, listOf("a", "b", "c"), "c", 1) != null) "past the end" else null
        }
        check("channel ids in an M3U link") {
            fun ids(vararg c: Pair<String, String>): List<String> { val seen = HashMap<String, Int>(); return c.map { Sources.m3uId(it.first, it.second, seen) } }
            val a = ids("http://h/live/u/p/1.ts" to "One", "http://h/live/u/p/2.ts" to "Two", "http://x/tv.m3u8?t=1" to "Three")
            val b = ids("http://h/live/u/p/9.ts" to "New", "http://h2:80/u2/p2/1" to "One", "http://h/live/u/p/2.ts" to "Two HD", "http://x/tv.m3u8?t=2" to "Three", "http://h/live/u/p/2.ts" to "Two")
            if (b.toSet().size != 5) "two the same: $b" else if (a != listOf(b[1], b[2], b[3])) "they changed: $a $b" else null
        }
        check("+1 channels") {
            val n = listOf("UK: ITV2+1", "ITV2 +1 HD", "ITV2 + 1").map { Guide.norm(it) }
            if (n.toSet().size != 1 || n[0] == Guide.norm("ITV2")) return@check "names: $n"
            if (Guide.norm("Sky Sports+") != Guide.norm("Sky Sports +")) return@check "a plain + was touched"
            val t = java.text.SimpleDateFormat("yyyyMMddHHmmss Z", java.util.Locale.US)
            val s = System.currentTimeMillis() / 1000 * 1000
            val xml = "<tv><channel id=\"i\"><display-name>ITV2</display-name></channel><programme channel=\"i\" start=\"${t.format(java.util.Date(s))}\" stop=\"${t.format(java.util.Date(s + 3_600_000))}\"><title>Show</title></programme></tv>"
            val p = Guide.parse(xml.byteInputStream(), listOf(Channel("1", "ITV2 HD", 1, "", null, null, ""), Channel("2", "ITV2+1", 2, "", null, null, "")))
            val main = p.programmes[p.keysByChannelId["1"]]?.firstOrNull(); val later = p.programmes[p.keysByChannelId["2"]]?.firstOrNull()
            if (main?.start != s || later?.start != s + 3_600_000) "listings: ${main?.start} ${later?.start} from $s" else null
        }
        check("numbered + channels") {
            val t = java.text.SimpleDateFormat("yyyyMMddHHmmss Z", java.util.Locale.US); val s = System.currentTimeMillis()
            val xml = "<tv><channel id=\"s\"><display-name>Sports+</display-name></channel><programme channel=\"s\" start=\"${t.format(java.util.Date(s))}\" stop=\"${t.format(java.util.Date(s + 3_600_000))}\"><title>Show</title></programme></tv>"
            val names = listOf("Sports+", "Sports+ 1", "UK: Sports+ 2 HD", "Sports+ +1")
            val p = Guide.parse(xml.byteInputStream(), names.mapIndexed { i, n -> Channel("$i", n, i, "", null, null, "") })
            p.keysByChannelId.keys.sorted().takeIf { it != listOf("0", "3") }?.let { "with listings: $it" }
        }
        check("names that only look like backups") {
            fun c(n: String) = Merge.isBackup(Channel("1", n, 1, "", null, null, ""))
            listOf("Altitude", "UK: Alternatives", "Mirrors", "Sky Sports 1").firstOrNull { c(it) }?.let { "“$it” was taken for a backup" }
                ?: listOf("Sports 1 (Backup)", "Sports 1 backup2", "Sports 1 ALT", "Sports 1 (2)", "Sports 1 alternative").firstOrNull { !c(it) }?.let { "“$it” wasn't" }
        }
        check("guide times without seconds") {
            val full = Guide.time("20260102183000 +0100")
            listOf("202601021830 +0100", "20260102183000+0100", "202601021730 +0000").firstOrNull { Guide.time(it) != full }?.let { "“$it” was read as ${Guide.time(it)}, not $full" }
                ?: if (full == 0L || Guide.time("20260102") != 0L) "$full" else null
        }
        check("an expired subscription") {
            fun r(status: String, exp: Any?) = Account.refusal(org.json.JSONObject().put("status", status).put("exp_date", exp ?: org.json.JSONObject.NULL))
            val now = System.currentTimeMillis() / 1000
            if (r("Active", "${now + 9_999}") != null || r("Active", null) != null || Account.refusal(null) != null) "a working one was called expired"
            else if (r("Active", "${now - 9_999}")?.contains("expired") != true || r("Expired", null)?.contains("expired") != true) "it wasn't noticed"
            else if (r("Banned", null)?.contains("banned") != true) "“Banned” wasn't noticed" else null
        }
        check("an update for another playlist") {
            val was = Repo.channels; val libs = Vod.cached(Vod.MOVIES)
            kotlinx.coroutines.runBlocking { Repo.refreshChannels(Store.playlist!!.copy(id = "other")) }
            if (Repo.channels !== was || Vod.cached(Vod.MOVIES) !== libs) "its channels went into this one" else null
        }
        check("showing a merged channel again") {
            fun e(name: String?, number: Int?, hidden: Boolean) = ChannelEdits.Edit(name, number, hidden)
            fun Map<String, ChannelEdits.Edit?>.say() = toSortedMap().map { (k, v) -> "$k:${v?.name}/${v?.number}/${v?.hidden}" }.joinToString(" ")
            val v = listOf("a", "b", "c")
            val all = mapOf("a" to e("N", null, true), "b" to e("N", 7, true), "c" to e("Own", null, true))
            val one = mapOf("a" to e(null, null, true), "b" to e(null, null, true))
            listOf(
                ChannelEdits.restored(all, "a", v, false).say() to "a:N/null/false b:N/7/false c:Own/null/false",
                ChannelEdits.restored(all, "a", v, true).say() to "a:null/null/null b:null/7/false c:Own/null/false",
                ChannelEdits.restored(one, "a", v, false).say() to "a:null/null/false",
                ChannelEdits.restored(all, "a", emptyList(), false).say() to "a:N/null/false",
            ).firstOrNull { it.first != it.second }?.let { "${it.first}, not ${it.second}" }
        }
        check("the move code") {
            val s = Move.Sender(ctx) {}
            val t0 = System.currentTimeMillis()
            if (s.codeIs("0000") || s.codeIs(null) || s.codeIs("1") || !s.codeIs(s.code)) return@check "it wasn't checked properly"
            if (System.currentTimeMillis() - t0 > 1_000) return@check "a mistyped code was slow"
            s.codeIs("2"); s.codeIs("3")
            if (System.currentTimeMillis() - t0 < 3_500) "codes can be tried as fast as you like" else if (!s.codeIs(s.code)) "the right one stopped working" else null
        }
        check("an update in an earlier release") {
            val r = Updater.latest("$server/releases/latest")
            if (r?.version != "98.0.0" || !r.apk.endsWith(".apk")) "found ${r?.version} ${r?.apk}" else null
        }
        Ui.test("selfcheck done")
    } }
}
