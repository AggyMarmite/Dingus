package app.dingus.tv

import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Canvas
import android.graphics.ColorFilter
import android.graphics.Matrix
import android.graphics.Paint
import android.graphics.PixelFormat
import android.graphics.drawable.Drawable
import android.os.Handler
import android.os.Looper
import android.util.LruCache
import android.view.View
import android.widget.ImageView
import java.io.File
import java.security.MessageDigest
import java.lang.ref.WeakReference
import java.util.concurrent.LinkedBlockingDeque
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit

/** Channel logos (kept sharp, with transparency). */
val Logos = ImageCache("logos", 16, Bitmap.Config.ARGB_8888, threads = 6, exact = true)
/** Film and show artwork: bigger, so stored at half the memory per pixel. */
val Posters = ImageCache("posters", 24, Bitmap.Config.RGB_565, threads = 4).apply { shimmer = true }
/** The big pictures behind a screen, kept apart from the posters: one full-screen picture is the size of thirty posters,
 *  and sharing the space pushed the posters out – so they kept loading again, flickering. */
val Backdrops = ImageCache("backdrops", 16, Bitmap.Config.RGB_565, threads = 2)

/**
 * Pictures from the internet: downloaded once (kept on the device), shrunk to the size they're shown at, and held
 * in a small memory cache – Fire Sticks don't have memory to spare.
 */
class ImageCache(private val name: String, megabytes: Int, private val config: Bitmap.Config, threads: Int = 3, private val exact: Boolean = false) {
    /** While a picture loads, a soft shimmer in its place (then the picture fades in). */
    var shimmer = false
    /** Newest requests first: what's on screen now loads before what you've already scrolled past. */
    private class Newest : LinkedBlockingDeque<Runnable>() {
        override fun offer(e: Runnable): Boolean = if (e is Later) offerLast(e) else offerFirst(e)
    }
    /** Fetching ahead of time: after everything that's actually wanted on screen. */
    private class Later(val r: Runnable) : Runnable by r
    /** Downloads. */
    private val pool = ThreadPoolExecutor(threads, threads, 30, TimeUnit.SECONDS, Newest())
    /** Pictures already saved on the device: read straight away, never stuck behind downloads. */
    private val disk = ThreadPoolExecutor(2, 2, 30, TimeUnit.SECONDS, Newest())
    private val main = Handler(Looper.getMainLooper())
    private val cache = object : LruCache<String, Bitmap>(megabytes * 1024 * 1024) {
        override fun sizeOf(key: String, value: Bitmap) = value.byteCount
    }
    /** Pictures that couldn't be had, and until when: tried again after a while (the network may have been down). */
    private val failed = HashMap<String, Long>()
    /** Pictures being fetched, with everyone waiting for each (the same poster can be in several rows). */
    private val waiting = HashMap<String, MutableList<(Bitmap?) -> Unit>>()
    private lateinit var dir: File

    fun init(ctx: Context) {
        dir = File(ctx.cacheDir, name).apply { mkdirs() }
        // Keep the saved pictures to a sensible size (oldest go first).
        Thread {
            val files = dir.listFiles() ?: return@Thread
            var total = files.sumOf { it.length() }
            val limit = (if (name == "posters") 200L else 60L) * 1024 * 1024
            if (total > limit) for (f in files.sortedBy { it.lastModified() }) { if (total <= limit * 3 / 4) break; total -= f.length(); f.delete() }
        }.start()
    }

    /** Space the saved pictures take on the device (bytes). */
    fun diskBytes(): Long = (dir.listFiles() ?: emptyArray()).sumOf { it.length() }

    /** Settings → About → Clear cache: the saved pictures go (they come back as you browse). */
    fun clearAll() {
        main.post { cache.evictAll() }
        synchronized(failed) { failed.clear() }
        (dir.listFiles() ?: emptyArray()).forEach { it.delete() }
    }

    /** Forget pictures in memory (e.g. when leaving a screen full of posters). */
    fun trim() = cache.trimToSize(cache.maxSize() / 3)

    private fun hasFailed(url: String): Boolean = synchronized(failed) {
        val t = failed[url] ?: return false
        if (System.currentTimeMillis() > t) { failed.remove(url); false } else true
    }

    /** Memory cache key: the same picture can be wanted at different sizes (the guide, the info bar). */
    private fun key(url: String, h: Int) = "$url#$h"

    /** Fetches [url] once however many ask; [wanted] says whether it's still needed when its turn comes. */
    private fun request(url: String, heightPx: Int, wanted: () -> Boolean, later: Boolean = false, wide: Boolean = false, done: (Bitmap?) -> Unit) {
        val k = key(url, heightPx)
        synchronized(waiting) {
            waiting[k]?.let { it.add(done); return }
            waiting[k] = mutableListOf(done)
        }
        val job = Runnable {
            // Scrolled away: not now. (Checked and dropped in one go: someone asking for it in between was never told.)
            if (synchronized(waiting) { (waiting[k]?.size == 1 && !wanted()).also { if (it) waiting.remove(k) } }) return@Runnable
            var again = 10 * 60_000L
            val bmp = try { fetch(url, heightPx, wide) } catch (e: Exception) {
                // (No connection, rather than no picture: tried again soon, not in ten minutes.)
                if (e is java.net.UnknownHostException || e is java.net.SocketException) again = 30_000L
                null
            }
            if (bmp == null) synchronized(failed) { failed[url] = System.currentTimeMillis() + again } else cache.put(k, bmp)
            val all = synchronized(waiting) { waiting.remove(k) } ?: return@Runnable
            main.post { all.forEach { it(bmp) } }
        }
        val saved = File(dir, hash(src(url, heightPx, wide))).let { it.exists() && it.length() > 0 }
        (if (saved) disk else pool).execute(if (later) Later(job) else job)
    }

    /** For views that draw logos themselves: the logo if it's ready, otherwise starts fetching it and calls [ready]. */
    fun get(url: String?, heightPx: Int, ready: () -> Unit): Bitmap? {
        if (url.isNullOrBlank()) return null
        cache.get(key(url, heightPx))?.let { return it }
        if (hasFailed(url)) return null
        if (synchronized(waiting) { waiting.containsKey(key(url, heightPx)) }) return null
        request(url, heightPx, { true }) { if (it != null) ready() }
        return null
    }

    /** Get these ready (downloaded and in memory) before they're needed, e.g. the guide's logos at start. */
    fun prefetch(urls: List<String?>, heightPx: Int) {
        for (u in urls) {
            if (u.isNullOrBlank() || cache.get(key(u, heightPx)) != null || hasFailed(u)) continue
            if (synchronized(waiting) { waiting.containsKey(key(u, heightPx)) }) continue
            request(u, heightPx, { true }, later = true) {}
        }
    }

    /** Shows the logo in [view]; [fallback] (e.g. the channel's initials) is shown only while there's no logo. */
    fun load(view: ImageView, url: String?, heightPx: Int, fallback: View? = null, wide: Boolean = false, keep: Boolean = false) {
        // The same picture already showing (a card drawn again): left as it is – clearing it first made it flash.
        if (!keep && url != null && view.tag == url && view.getTag(R.id.imageShown) == key(url, heightPx) && view.drawable != null && view.drawable !is Shimmer) {
            fallback?.visibility = View.GONE; return
        }
        view.setTag(R.id.imageShown, null)
        view.tag = url
        if (keep) { loadKeeping(view, url, heightPx, wide); return }
        view.setImageDrawable(null)
        fallback?.visibility = View.VISIBLE
        if (url.isNullOrBlank() || hasFailed(url)) return
        cache.get(key(url, heightPx))?.let { view.setImageBitmap(it); view.setTag(R.id.imageShown, key(url, heightPx)); fallback?.visibility = View.GONE; return }
        val placeholder = if (shimmer && !Ui.lite) Shimmer() else null
        if (placeholder != null) { view.setImageDrawable(placeholder); fallback?.visibility = View.GONE }
        val ref = WeakReference(view)
        val fb = WeakReference(fallback)
        request(url, heightPx, { ref.get()?.tag == url }, wide = wide) { bmp ->
            val v = ref.get()
            if (v == null || v.tag != url) return@request
            if (bmp != null) {
                if (placeholder != null && v.drawable === placeholder) {
                    placeholder.stop()
                    val t = android.graphics.drawable.TransitionDrawable(arrayOf(placeholder, android.graphics.drawable.BitmapDrawable(v.resources, bmp))).apply { isCrossFadeEnabled = true }
                    v.setImageDrawable(t); t.startTransition(200)
                } else v.setImageBitmap(bmp)
                v.setTag(R.id.imageShown, key(url, heightPx))
                fb.get()?.visibility = View.GONE
            } else if (placeholder != null) { placeholder.stop(); v.setImageDrawable(null); fb.get()?.visibility = View.VISIBLE }
        }
    }

    /** A soft band of light sweeping across a dark tile (cheap to draw, and only while it's on screen). */
    class Shimmer : Drawable() {
        private val base = Paint().apply { color = 0xFF1A2130.toInt() }
        private val band = Paint(Paint.ANTI_ALIAS_FLAG)
        private val started = android.os.SystemClock.uptimeMillis()
        private var running = true
        private val next = Runnable { invalidateSelf() }
        fun stop() { running = false; unscheduleSelf(next) }
        override fun draw(c: Canvas) {
            val b = bounds
            c.drawRect(b, base)
            val w = b.width().toFloat()
            val t = ((android.os.SystemClock.uptimeMillis() - started) % 1400L) / 1400f
            val x = b.left - w + t * 3 * w
            band.shader = android.graphics.LinearGradient(x, 0f, x + w, 0f, intArrayOf(0x001A2130, 0x55344158, 0x001A2130), null, android.graphics.Shader.TileMode.CLAMP)
            c.drawRect(b, band)
            // (About 12 times a second: plenty for a soft shimmer, and light on the Fire Stick with many on screen.)
            if (running && callback != null) scheduleSelf(next, android.os.SystemClock.uptimeMillis() + 80)
        }
        override fun setAlpha(alpha: Int) { base.alpha = alpha; band.alpha = alpha }
        override fun setColorFilter(filter: ColorFilter?) {}
        @Suppress("OVERRIDE_DEPRECATION")
        override fun getOpacity(): Int = PixelFormat.OPAQUE
    }

    /**
     * A big picture (behind the screen): the old one stays until the new one's ready, then the new one fades in – no
     * flash of empty background, and nothing to draw while you're still moving.
     */
    private fun loadKeeping(view: ImageView, url: String?, heightPx: Int, wide: Boolean) {
        if (url.isNullOrBlank() || hasFailed(url)) { view.setImageDrawable(null); return }
        fun put(b: Bitmap) {
            val old = view.drawable
            val new = CoverDrawable(b)
            if (old == null || Ui.lite) { view.setImageDrawable(new); return }
            val oldD = (old as? android.graphics.drawable.TransitionDrawable)?.let { it.getDrawable(it.numberOfLayers - 1) } ?: old
            val t = android.graphics.drawable.TransitionDrawable(arrayOf(oldD, new)).apply { isCrossFadeEnabled = true }
            view.setImageDrawable(t); t.startTransition(360)
        }
        cache.get(key(url, heightPx))?.let { put(it); return }
        val ref = WeakReference(view)
        request(url, heightPx, { ref.get()?.tag == url }, wide = wide) { bmp ->
            val v = ref.get()
            if (v != null && v.tag == url && bmp != null) put(bmp)
        }
    }

    /**
     * A picture drawn cover-fitted into whatever it's given. Used for the crossfade: a plain bitmap in a
     * TransitionDrawable is stretched to fill the view, so pictures of different shapes came out distorted.
     */
    private class CoverDrawable(private val bmp: Bitmap) : Drawable() {
        private val paint = Paint(Paint.ANTI_ALIAS_FLAG or Paint.FILTER_BITMAP_FLAG)
        private val m = Matrix()
        override fun draw(c: Canvas) {
            val b = bounds
            if (b.isEmpty || bmp.width <= 0 || bmp.height <= 0) return
            val s = maxOf(b.width().toFloat() / bmp.width, b.height().toFloat() / bmp.height)
            m.setScale(s, s)
            m.postTranslate(b.left + (b.width() - bmp.width * s) / 2f, b.top + (b.height() - bmp.height * s) / 2f)
            c.save(); c.clipRect(b); c.drawBitmap(bmp, m, paint); c.restore()
        }
        override fun setAlpha(alpha: Int) { paint.alpha = alpha }
        override fun setColorFilter(filter: ColorFilter?) { paint.colorFilter = filter }
        @Suppress("OVERRIDE_DEPRECATION")
        override fun getOpacity(): Int = PixelFormat.TRANSLUCENT
    }

    private val tmdbSize = Regex("""(image\.tmdb\.org/t/p/)(original|w\d+)/""")

    /**
     * Where to get [url] from: artwork on TMDB (which most providers use) comes in several sizes, so the one
     * nearest what's shown is fetched rather than the full size original – far less to download.
     */
    private fun src(url: String, heightPx: Int, wide: Boolean): String {
        if (exact || !url.contains("image.tmdb.org/t/p/")) return url
        // The width needed: posters are 2:3, [wide] pictures (backdrops, episode stills) 16:9.
        val need = if (wide) heightPx * 16 / 9 else heightPx * 2 / 3
        val w = when { need <= 185 -> "w185"; need <= 342 -> "w342"; need <= 500 -> "w500"; need <= 780 -> "w780"; need <= 1280 -> "w1280"; else -> "original" }
        return tmdbSize.replace(url) { it.groupValues[1] + w + "/" }
    }

    private fun fetch(original: String, heightPx: Int, wide: Boolean): Bitmap? {
        val url = src(original, heightPx, wide)
        val f = File(dir, hash(url))
        if (!f.exists() || f.length() == 0L) {
            val tmp = File(dir, f.name + ".tmp." + Thread.currentThread().id)
            Net.open(url, 10_000).use { i -> tmp.outputStream().use { o -> i.copyTo(o) } }
            tmp.renameTo(f)
        }
        val o = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        BitmapFactory.decodeFile(f.path, o)
        if (o.outHeight <= 0) { f.delete(); return null } // (not a picture – an error page, say: not kept, so it's asked for again)
        var sample = 1
        while (o.outHeight / (sample * 2) >= heightPx) sample *= 2
        val b = BitmapFactory.decodeFile(f.path, BitmapFactory.Options().apply { inSampleSize = sample; inPreferredConfig = config }) ?: run { f.delete(); return null }
        if (!exact) return b
        // Logos: down to the size they're shown at (no bigger than needed: more stay in memory, so they're there next time).
        val scale = minOf(1f, heightPx.toFloat() / b.height, heightPx * 2.4f / b.width)
        if (scale > 0.85f) return b
        val out = Bitmap.createScaledBitmap(b, maxOf(1, (b.width * scale).toInt()), maxOf(1, (b.height * scale).toInt()), true)
        if (out !== b) b.recycle()
        return out
    }

    private fun hash(s: String) = MessageDigest.getInstance("SHA-1").digest(s.toByteArray()).joinToString("") { "%02x".format(it) }
}
