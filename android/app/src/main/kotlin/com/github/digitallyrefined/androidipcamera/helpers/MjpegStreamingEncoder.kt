package com.github.digitallyrefined.androidipcamera.helpers

import android.content.ComponentCallbacks2
import android.content.Context
import android.content.SharedPreferences
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.ImageFormat
import android.graphics.Matrix
import android.graphics.Rect
import android.graphics.YuvImage
import android.os.SystemClock
import android.util.Log
import androidx.camera.core.ImageProxy
import androidx.preference.PreferenceManager
import java.io.ByteArrayOutputStream
import java.util.Locale
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.Semaphore
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicReference

/**
 * MJPEG streaming encoder implementation.
 * Handles JPEG compression, image transformations, and MJPEG streaming to clients.
 *
 * Threading: the producers ([processNv21Frame] from the Camera1 preview callback —
 * camera bus thread, and [processFrame] from the CameraX analyzer) only rate-gate, copy
 * the frame into a pooled buffer and publish it (latest-wins). Rotation/mirroring, JPEG
 * encoding and client broadcast run on a dedicated worker thread, so a 30-60ms encode
 * never stalls the producer thread.
 *
 * Transformation fast path: rotate/mirror are applied directly on the NV21 buffer in one pass
 * (mirror first, then clockwise rotation — matching the legacy Matrix.postScale/postRotate
 * pipeline), then the frame is JPEG-encoded ONCE, for 90°-step rotations and even dims.
 * The legacy bitmap path (JPEG → decode → transform → re-encode) covers scale/contrast,
 * odd dims, and non-90° rotation values.
 */
class MjpegStreamingEncoder(
    private val context: Context,
    private val onLog: (String) -> Unit = {}
) : StreamingEncoder {
    companion object {
        private const val TAG = "MjpegStreamingEncoder"
        private const val PERF_WINDOW_MS = 30_000L
        private const val POOL_MAX = 3
    }

    private var nv21RowBuffer: ByteArray? = null

    private fun prefStringWithFallback(prefs: android.content.SharedPreferences, vararg keys: String): String? {
        for (k in keys) {
            if (prefs.contains(k)) return prefs.getString(k, null)
        }
        return null
    }

    private var lastFrameTime = 0L
    private var captureRunning = false

    // ------------------------------------------------------------------
    // Cached per-camera transform config (no per-frame pref lookups).
    // Invalidated by writers calling invalidateXform; a prefs change
    // listener is kept only as a bypass.
    // ------------------------------------------------------------------
    private class XformCfg(
        val fps: Int,
        val rotation: Int,
        val scale: Float,
        val contrast: Int,
        val mirror: Boolean
    ) {
        // 非 90° 倍数旋转也走 legacy Matrix 路径：快路径 transformNv21 的 when 无非 90° 分支
        val legacyNeeded: Boolean get() = scale != 1.0f || contrast != 0 || rotation % 90 != 0
    }

    @Volatile private var cfgCache: XformCfg? = null
    @Volatile private var prefsDirty = true
    // cfgCache/prefsDirty 双线程访问（编码 worker + 写入方/监听器线程）：置脏与重建必须
    // 同锁，否则重建途中到达的 invalidate 会被"读后清"吞掉=一次切换丢失
    private val cfgLock = Any()
    private val prefsListener = SharedPreferences.OnSharedPreferenceChangeListener { _, key ->
        // 监听器置脏打点：若 rotate/mirror 经此处置脏，说明有写入方漏调 invalidateXform
        synchronized(cfgLock) { prefsDirty = true }
        Log.i(TAG, "xform dirty via prefs listener: $key")
    }
    // prefs listener 是否已注册（须声明在 init 之前：Kotlin 按声明顺序初始化）
    private var prefsRegistered = false

    init {
        try {
            PreferenceManager.getDefaultSharedPreferences(context)
                .registerOnSharedPreferenceChangeListener(prefsListener)
            prefsRegistered = true
        } catch (_: Exception) {}
    }

    /**
     * 主动失效：rotate/mirror/fps 等写入方直接调用本方法置脏缓存（下一帧生效）。
     * SharedPreferences 监听器仅作旁路兜底。
     */
    fun invalidateXform(reason: String) {
        synchronized(cfgLock) { prefsDirty = true }
        Log.i(TAG, "xform invalidated: $reason")
    }

    /** Single active backend at a time → producer-side state needs no synchronization. */
    private fun currentCfg(): XformCfg = synchronized(cfgLock) {
        val cached = cfgCache
        if (cached != null && !prefsDirty) return cached
        val fresh = readXformPrefs()
        cfgCache = fresh
        prefsDirty = false
        Log.i(TAG, "xform rebuilt: rot=${fresh.rotation} mirror=${fresh.mirror} fps=${fresh.fps} scale=${fresh.scale} contrast=${fresh.contrast}")
        fresh
    }

    private fun readXformPrefs(): XformCfg {
        val prefs = PreferenceManager.getDefaultSharedPreferences(context)
        val fps = (prefs.getString("stream_fps", "30")?.toIntOrNull() ?: 30).coerceIn(1, 60)
        val camId = prefs.getString("camera_id", null)
        val rotation = if (camId != null) {
            val phys = camId.substringAfter(':', camId)
            when {
                prefs.contains("camera_rotate_$camId") -> prefs.getInt("camera_rotate_$camId", 0)
                prefs.contains("camera_rotate_$phys") -> prefs.getInt("camera_rotate_$phys", 0)
                else -> 0
            }
        } else 0
        val totalRotation = ((rotation % 360) + 360) % 360
        val scaleFactor = if (camId != null) {
            val phys = camId.substringAfter(':', camId)
            prefStringWithFallback(prefs, "stream_scale_$camId", "stream_scale_$phys")?.toFloatOrNull() ?: 1.0f
        } else 1.0f
        val contrastValue = if (camId != null) {
            val phys = camId.substringAfter(':', camId)
            prefStringWithFallback(prefs, "camera_contrast_$camId", "camera_contrast_$phys")?.toIntOrNull() ?: 0
        } else 0
        val mirror = if (camId != null) {
            val phys = camId.substringAfter(':', camId)
            prefStringWithFallback(prefs, "mirror_$camId", "mirror_$phys")?.toBoolean() ?: false
        } else false
        return XformCfg(fps, totalRotation, scaleFactor, contrastValue, mirror)
    }

    // ------------------------------------------------------------------
    // Frame pool + latest-wins slot + encoder worker.
    // ------------------------------------------------------------------
    private val poolLock = Any()
    private val bufPool = ArrayDeque<ByteArray>()

    private class Frame(val bytes: ByteArray, val w: Int, val h: Int)
    /** Latest-wins slot: a new frame replaces a pending one (the stale buffer goes back to the pool). */
    private val slotRef = AtomicReference<Frame?>(null)
    /** Wake permits; may over-count (extra permits just cause a no-op iteration). */
    private val wake = Semaphore(0)
    @Volatile private var workerRunning = false

    /** Pool-first, allocate on miss. Steady state is bounded: every allocated buffer eventually
     *  cycles back through [recycleBuf] (publish → encode → recycle, or publish-replace, or stop),
     *  so live buffers settle at slot(1) + encoding(1) + pool(≤3). Stale-size buffers (resolution
     *  change) are dropped to keep the pool from filling with unusable arrays. */
    private fun obtainBuf(size: Int): ByteArray {
        synchronized(poolLock) {
            while (bufPool.isNotEmpty()) {
                val b = bufPool.removeFirst()
                if (b.size == size) return b
            }
        }
        return ByteArray(size)
    }

    private fun recycleBuf(b: ByteArray) = synchronized(poolLock) {
        if (bufPool.size < POOL_MAX) bufPool.add(b)
    }

    private fun ensureWorker() {
        if (workerRunning) return
        synchronized(this) {
            if (workerRunning) return
            // stop() 已把捕获门关掉时不得复活 worker（stop 后迟到的相机帧经此路径
            // 会拉起无人管辖的新线程）
            if (!captureRunning) return
            workerRunning = true
            Thread({ workerLoop() }, "MjpegEncode").apply {
                isDaemon = false
                start()
            }.also { workerThread = it }
        }
    }

    private fun publishFrame(f: Frame) {
        if (!workerRunning) { recycleBuf(f.bytes); return }
        val stale = slotRef.getAndSet(f)
        if (stale != null) { perf.dropBusy++; recycleBuf(stale.bytes) }
        wake.release()
    }

    private fun workerLoop() {
        while (workerRunning) {
            val f = slotRef.getAndSet(null)
            if (f != null) { encodeOne(f); continue }
            try { wake.tryAcquire(500, TimeUnit.MILLISECONDS) } catch (_: InterruptedException) {}
        }
        slotRef.getAndSet(null)?.let { recycleBuf(it.bytes) }
    }

    // ------------------------------------------------------------------
    // Perf instrumentation.
    // Producer-side counters are volatile (incremented on callback threads);
    // the rest is worker-confined.
    // ------------------------------------------------------------------
    private class Perf {
        @Volatile var dropThrottle = 0L
        @Volatile var dropBusy = 0L
        var encoded = 0L
        var transformNs = 0L
        var encodeNs = 0L
        var maxEncodeNs = 0L
        var windowStart = 0L
    }
    private val perf = Perf()

    private fun maybeLogPerf(now: Long) {
        if (perf.windowStart == 0L) { perf.windowStart = now; return }
        val dt = now - perf.windowStart
        if (dt < PERF_WINDOW_MS) return
        val fps = perf.encoded * 1000.0 / dt
        val transformAvg = if (perf.encoded > 0) perf.transformNs / perf.encoded / 1e6 else 0.0
        val encodeAvg = if (perf.encoded > 0) perf.encodeNs / perf.encoded / 1e6 else 0.0
        val encodeMax = perf.maxEncodeNs / 1e6
        val msg = String.format(
            Locale.US,
            "perf: %.1ffps encoded=%d throttleDrop=%d busyDrop=%d transform=%.1fms encode=%.1fms max=%.1fms",
            fps, perf.encoded, perf.dropThrottle, perf.dropBusy, transformAvg, encodeAvg, encodeMax
        )
        Log.i(TAG, msg)
        try { onLog(msg) } catch (_: Exception) {}
        perf.encoded = 0; perf.transformNs = 0; perf.encodeNs = 0; perf.maxEncodeNs = 0
        perf.dropThrottle = 0; perf.dropBusy = 0
        perf.windowStart = now
    }

    override fun processFrame(image: ImageProxy) {
        try {
            probeCallbackGap()
            if (!hasClients()) return
            val crop = image.cropRect
            val w = crop.width(); val h = crop.height()
            if (!throttle()) return
            val len = w * h * 3 / 2
            val buf = obtainBuf(len)
            if (nv21RowBuffer == null || nv21RowBuffer!!.size < image.planes[0].rowStride) {
                nv21RowBuffer = ByteArray(image.planes[0].rowStride)
            }
            val converted = convertYUV420toNV21(image, buf, nv21RowBuffer)
            if (converted !== buf) recycleBuf(buf)   // not expected; keep the fresh array
            ensureWorker()
            publishFrame(Frame(converted, w, h))
        } catch (e: OutOfMemoryError) {
            handleOutOfMemory("processFrame")
        } catch (e: Exception) {
            Log.e(TAG, "processFrame: ${e.message}")
        }
    }

    /** Camera1 preview callback path (NV21 bytes, no ImageProxy). Copies and hands off —
     *  must stay fast: the camera buffer is re-queued right after this returns.
     *  与 processFrame 同款双 catch：缺失时 OOM/异常沿回调链杀进程，且回调缓冲不归还=帧流断。 */
    fun processNv21Frame(nv21: ByteArray, width: Int, height: Int) {
        try {
            probeCallbackGap()
            if (!hasClients()) return
            if (!throttle()) return
            val len = width * height * 3 / 2
            if (nv21.size < len) return
            val buf = obtainBuf(len)
            System.arraycopy(nv21, 0, buf, 0, len)
            ensureWorker()
            publishFrame(Frame(buf, width, height))
        } catch (e: OutOfMemoryError) {
            handleOutOfMemory("processNv21Frame")
        } catch (e: Exception) {
            Log.e(TAG, "processNv21Frame: ${e.message}")
        }
    }

    /** Producer-side fps gate（单调时钟：墙钟 NTP 回拨会造成帧突发/短暂全丢）。 */
    private fun throttle(): Boolean {
        val delay = 1000L / currentCfg().fps
        val now = android.os.SystemClock.elapsedRealtime()
        if (now - lastFrameTime < delay) { perf.dropThrottle++; return false }
        lastFrameTime = now
        return true
    }

    /** Producer-side delivery probe: gap between consecutive camera callbacks. Distinguishes a
     *  HAL / main-looper stall (callback gap ≈ sink gap) from an encoder-worker stall (sink gap
     *  while callbacks stay smooth). Producer-confined; single active backend at a time. */
    private var lastCallbackElapsed = 0L
    private fun probeCallbackGap() {
        val now = SystemClock.elapsedRealtime()
        val gap = if (lastCallbackElapsed != 0L) now - lastCallbackElapsed else 0L
        lastCallbackElapsed = now
        if (gap > 300) Log.w(TAG, "camera callback gap ${gap}ms (HAL/main stall?)")
    }

    /**
     * Local (non-socket) JPEG consumers, e.g. the merged-stream sender. While any sink is
     * registered [hasClients] is true, so the camera-demand gates serve them. Sinks are invoked
     * on the encoder worker thread.
     */
    private val localSinks = CopyOnWriteArrayList<MjpegSink>()
    fun interface MjpegSink { fun onJpeg(jpeg: ByteArray, ptsNs: Long) }
    fun addLocalSink(sink: MjpegSink) { localSinks.addIfAbsent(sink) }
    fun removeLocalSink(sink: MjpegSink) { localSinks.remove(sink) }

    private fun broadcastJpeg(jpegBytes: ByteArray) {
        if (localSinks.isNotEmpty()) {
            val ptsNs = System.nanoTime()
            localSinks.forEach { sink ->
                try { sink.onJpeg(jpegBytes, ptsNs) } catch (e: Exception) {
                    Log.w(TAG, "local sink: ${e.message}")
                }
            }
        }
    }

    override fun handleRemoteControl(key: String, value: String): Boolean {
        val prefs = PreferenceManager.getDefaultSharedPreferences(context)
        // cam.param 白名单（StreamingService）只放行 fps 到这里；rotate/mirror 走 service 侧
        // invalidateXform 直调路径，不经过本方法。
        return when (key) {
            "fps" -> {
                val fps = value.toIntOrNull() ?: return false
                if (fps in 1..60) {
                    prefs.edit().putString("stream_fps", value).apply()
                    // 写 prefs 后直接置脏（prefs 监听器仅作旁路兜底）
                    invalidateXform("fps=$fps")
                    true
                } else {
                    false
                }
            }
            else -> false
        }
    }

    override fun start() {
        captureRunning = true
        // stop 反注册过 prefs 监听器：start 重注册（旁路兜底恢复）+ 置脏
        // （不置脏会让相机停启之后远程改的 xform 参数永不生效）
        if (!prefsRegistered) {
            try {
                PreferenceManager.getDefaultSharedPreferences(context)
                    .registerOnSharedPreferenceChangeListener(prefsListener)
                prefsRegistered = true
            } catch (_: Exception) {}
        }
        synchronized(cfgLock) { prefsDirty = true }
    }

    /** 编码 worker 线程引用：stop join 该线程并反注册 prefs listener，
     *  保证 stop 返回后不再有编码活动（防旧/新 worker 并发写 jpegOut=花屏）。 */
    @Volatile private var workerThread: Thread? = null

    override fun stop() {
        // 与 ensureWorker 同锁：防"stop 置 flag 后、join 前 start 复活 worker"的并发窗口
        synchronized(this) {
            captureRunning = false
            workerRunning = false
            slotRef.getAndSet(null)?.let { recycleBuf(it.bytes) }
            wake.release()   // 唤醒 tryAcquire(500ms) 等待中的 worker 让它立即见到退出标志
            workerThread?.let { t ->
                try { t.join(1000) } catch (_: InterruptedException) { Thread.currentThread().interrupt() }
                if (t.isAlive) Log.w(TAG, "worker join(1000) timed out — legacy pipeline still encoding")
            }
            workerThread = null
        }
        if (prefsRegistered) {
            try {
                PreferenceManager.getDefaultSharedPreferences(context)
                    .unregisterOnSharedPreferenceChangeListener(prefsListener)
            } catch (_: Exception) {}
            prefsRegistered = false
        }
    }

    override fun hasClients(): Boolean {
        return localSinks.isNotEmpty()
    }

    /** 内存压力收缩（handleOutOfMemory 调用；service 侧 OOM 兜底另经
     *  DeviceMemoryHelper.updateMemoryPressure 上报）。 */
    fun onMemoryPressure(severe: Boolean) {
        nv21RowBuffer = null
        slotRef.getAndSet(null)?.let { recycleBuf(it.bytes) }
        synchronized(poolLock) { bufPool.clear() }
        xformBuf = null
        if (severe) {
            DeviceMemoryHelper.updateMemoryPressure(ComponentCallbacks2.TRIM_MEMORY_RUNNING_CRITICAL)
        }
    }

    private fun handleOutOfMemory(source: String) {
        Log.e(TAG, "Out of memory in $source")
        onMemoryPressure(severe = true)
        try {
            System.gc()
        } catch (_: Exception) {
        }
    }

    /** Reusable JPEG output stream. Worker-confined. */
    private val jpegOut = ByteArrayOutputStream(256 * 1024)
    /** Rotate/mirror destination buffer. Worker-confined, reused across frames. */
    private var xformBuf: ByteArray? = null

    private fun applyTransformations(
        jpegBytes: ByteArray,
        rotation: Int,
        scaleFactor: Float,
        contrastValue: Int,
        jpegQuality: Int,
        mirror: Boolean = false
    ): ByteArray {
        var bitmap: Bitmap? = null
        try {
            val decodeOptions = BitmapFactory.Options().apply {
                inPreferredConfig = if (DeviceMemoryHelper.isUnderMemoryPressure()) {
                    Bitmap.Config.RGB_565
                } else {
                    Bitmap.Config.ARGB_8888
                }
            }
            bitmap = BitmapFactory.decodeByteArray(jpegBytes, 0, jpegBytes.size, decodeOptions)
            if (bitmap != null) {
                val matrix = Matrix()

                // Apply Mirror (horizontal flip) before rotation
                if (mirror) {
                    matrix.postScale(-1f, 1f)
                    matrix.postTranslate(bitmap.width.toFloat(), 0f)
                }

                // Apply Rotation
                if (rotation != 0) {
                    matrix.postRotate(rotation.toFloat())
                }

                // Apply Scaling
                if (scaleFactor != 1.0f) {
                    matrix.postScale(scaleFactor, scaleFactor)
                }

                // Create new bitmap with rotation and scaling applied
                val transformedBitmap = Bitmap.createBitmap(
                    bitmap, 0, 0, bitmap.width, bitmap.height, matrix, true
                )

                if (transformedBitmap != bitmap) {
                    bitmap.recycle()
                    bitmap = transformedBitmap
                }

                // Contrast allocates another full-size bitmap — skip under memory pressure.
                if (contrastValue != 0 && !DeviceMemoryHelper.isUnderMemoryPressure()) {
                    val contrastFactor = 1.0f + (contrastValue / 100.0f)

                    val contrastColorMatrix = android.graphics.ColorMatrix().apply {
                        set(floatArrayOf(
                            contrastFactor, 0f, 0f, 0f, 0f,  // Red
                            0f, contrastFactor, 0f, 0f, 0f,  // Green
                            0f, 0f, contrastFactor, 0f, 0f,  // Blue
                            0f, 0f, 0f, 1f, 0f               // Alpha
                        ))
                    }

                    val paint = android.graphics.Paint().apply {
                        colorFilter = android.graphics.ColorMatrixColorFilter(contrastColorMatrix)
                    }

                    val contrastedBitmap = Bitmap.createBitmap(
                        bitmap.width, bitmap.height, bitmap.config
                    )
                    val canvas = android.graphics.Canvas(contrastedBitmap)
                    canvas.drawBitmap(bitmap, 0f, 0f, paint)

                    bitmap.recycle()
                    bitmap = contrastedBitmap
                }

                // Convert back to JPEG bytes
                val outputStream = ByteArrayOutputStream()
                bitmap.compress(Bitmap.CompressFormat.JPEG, jpegQuality, outputStream)
                val result = outputStream.toByteArray()
                bitmap.recycle()
                bitmap = null
                outputStream.close()
                return result
            }
        } catch (e: OutOfMemoryError) {
            handleOutOfMemory("applyTransformations")
        } catch (e: Exception) {
            Log.e(TAG, "Error transforming image: ${e.message}")
            // Continue with original image if transforming image fails
        } finally {
            bitmap?.recycle()
        }
        return jpegBytes
    }

    /** The worker: transform (fast path) → encode once → broadcast → recycle the frame buffer. */
    private fun encodeOne(f: Frame) {
        try {
            val t0 = System.nanoTime()
            val cfg = currentCfg()
            val quality = DeviceMemoryHelper.mjpegJpegQuality(context)
            var src = f.bytes
            var w = f.w
            var h = f.h
            val oddDims = w % 2 != 0 || h % 2 != 0
            // 快路径只支持 90° 步进旋转（transformNv21 的 when 无 else 分支，非 90 倍数
            // 会留下整帧未写入的 dst=输出残影/垃圾）——其余角度落 legacy Matrix 路径
            val fastXform = !cfg.legacyNeeded && !oddDims &&
                ((cfg.rotation != 0 || cfg.mirror) && cfg.rotation % 90 == 0)
            var transformDelta = 0L
            if (fastXform) {
                val dst = xformBuf?.takeIf { it.size >= src.size } ?: ByteArray(src.size).also { xformBuf = it }
                val t1 = System.nanoTime()
                transformNv21(src, w, h, dst, cfg.rotation, cfg.mirror)
                transformDelta = System.nanoTime() - t1
                perf.transformNs += transformDelta
                src = dst
                if (cfg.rotation == 90 || cfg.rotation == 270) { val t = w; w = h; h = t }
            }
            jpegOut.reset()
            YuvImage(src, ImageFormat.NV21, w, h, null).compressToJpeg(Rect(0, 0, w, h), quality, jpegOut)
            var jpegBytes = jpegOut.toByteArray()
            if (cfg.legacyNeeded || oddDims) {
                // Legacy bitmap pipeline (scale/contrast, or degenerate dims): encode → decode →
                // transform → re-encode. Rarely taken.
                jpegBytes = applyTransformations(jpegBytes, cfg.rotation, cfg.scale, cfg.contrast, quality, cfg.mirror)
            }
            broadcastJpeg(jpegBytes)
            val done = System.nanoTime()
            perf.encodeNs += (done - t0) - transformDelta
            if (done - t0 > perf.maxEncodeNs) perf.maxEncodeNs = done - t0
            perf.encoded++
            maybeLogPerf(System.currentTimeMillis())
        } catch (e: OutOfMemoryError) {
            handleOutOfMemory("encodeOne")
        } catch (e: Exception) {
            Log.e(TAG, "encodeOne: ${e.message}")
        } finally {
            recycleBuf(f.bytes)
        }
    }

    /**
     * Rotate (clockwise, matching [Matrix.postRotate]) and horizontal-mirror an NV21 frame in a
     * single pass. Mirroring is applied FIRST (legacy matrix order: postScale(-1,1) before
     * postRotate). [dst] must be w*h*3/2 bytes — rotation swaps w/h but the byte count matches.
     * Per-dst-pixel inverse mapping:
     *   0°:   (x,y) → (x, y)              [mirror: (W-1-x, y)]
     *   90°:  (x,y) → (y, dstW-1-x)       [mirror: (W-1-y, dstW-1-x)]
     *   180°: (x,y) → (W-1-x, H-1-y)      [mirror: (x, H-1-y) — plain vflip]
     *   270°: (x,y) → (dstH-1-y, x)       [mirror: (W-dstH+y, x)]
     * Chroma is the VU-pair grid (W/2 × H/2 units of 2 bytes): same mapping on the pair grid,
     * V/U byte order preserved.
     */
    private fun transformNv21(src: ByteArray, w: Int, h: Int, dst: ByteArray, rotation: Int, mirror: Boolean) {
        val swap = rotation == 90 || rotation == 270
        val dstW = if (swap) h else w
        val dstH = if (swap) w else h
        var di = 0
        when (rotation) {
            0 -> for (y in 0 until h) {
                val row = y * w
                if (mirror) { for (x in 0 until w) dst[di++] = src[row + (w - 1 - x)] }
                else { System.arraycopy(src, row, dst, di, w); di += w }
            }
            180 -> for (y in 0 until h) {
                val row = (h - 1 - y) * w
                if (mirror) { System.arraycopy(src, row, dst, di, w); di += w }   // vflip
                else { for (x in 0 until w) dst[di++] = src[row + (w - 1 - x)] }
            }
            90 -> for (y in 0 until dstH) {
                val sx = if (mirror) w - 1 - y else y
                val syTop = dstW - 1
                for (x in 0 until dstW) dst[di++] = src[(syTop - x) * w + sx]
            }
            270 -> for (y in 0 until dstH) {
                val sx = if (mirror) w - dstH + y else dstH - 1 - y
                for (x in 0 until dstW) dst[di++] = src[x * w + sx]
            }
        }
        // Chroma: VU pairs, grid (w/2 × h/2) → (dstW/2 × dstH/2).
        val cw = w / 2; val ch = h / 2
        val dcw = dstW / 2; val dch = dstH / 2
        val srcChroma = w * h
        var dci = dstW * dstH
        when (rotation) {
            0 -> for (y in 0 until ch) {
                val row = srcChroma + y * cw * 2
                if (mirror) {
                    for (x in 0 until cw) { val so = row + (cw - 1 - x) * 2; dst[dci] = src[so]; dst[dci + 1] = src[so + 1]; dci += 2 }
                } else { System.arraycopy(src, row, dst, dci, cw * 2); dci += cw * 2 }
            }
            180 -> for (y in 0 until ch) {
                val row = srcChroma + (ch - 1 - y) * cw * 2
                if (mirror) { System.arraycopy(src, row, dst, dci, cw * 2); dci += cw * 2 }   // vflip
                else {
                    for (x in 0 until cw) { val so = row + (cw - 1 - x) * 2; dst[dci] = src[so]; dst[dci + 1] = src[so + 1]; dci += 2 }
                }
            }
            90 -> for (y in 0 until dch) {
                val sxu = if (mirror) cw - 1 - y else y
                val syuTop = dcw - 1
                for (x in 0 until dcw) {
                    val so = srcChroma + ((syuTop - x) * cw + sxu) * 2
                    dst[dci] = src[so]; dst[dci + 1] = src[so + 1]; dci += 2
                }
            }
            270 -> for (y in 0 until dch) {
                val sxu = if (mirror) cw - dch + y else dch - 1 - y
                for (x in 0 until dcw) {
                    val so = srcChroma + (x * cw + sxu) * 2
                    dst[dci] = src[so]; dst[dci + 1] = src[so + 1]; dci += 2
                }
            }
        }
    }

}
