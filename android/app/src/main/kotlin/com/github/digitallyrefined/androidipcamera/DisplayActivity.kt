package com.github.digitallyrefined.androidipcamera

import android.media.MediaCodec
import android.media.MediaFormat
import java.nio.ByteBuffer
import android.os.Build
import android.os.Bundle
import android.view.Surface
import android.view.SurfaceHolder
import android.view.SurfaceView
import android.view.WindowManager
import androidx.appcompat.app.AppCompatActivity
import com.github.digitallyrefined.androidipcamera.activities.MainActivity
import com.github.digitallyrefined.androidipcamera.helpers.DisplayChannel
import com.github.digitallyrefined.androidipcamera.helpers.H264Bitstream

/**
 * 副屏显示端：全屏 SurfaceView + MediaCodec H.264 硬解直渲，
 * 目标延迟 ≤100ms。数据来自 [DisplayChannel]（54350，PC forward 拨入）。
 *
 * - 生命周期：由 StreamingService 的 screen.start/stop 命令拉起/关闭；
 *   Activity 存活期间自持 DisplayChannel（finish 即断流）。
 * - 常亮：FLAG_KEEP_SCREEN_ON（副屏场景本就插电）。
 * - 解码：首关键帧提取 SPS/PPS 配置 MediaCodec；SPS/PPS 代际变化（PC 分辨率切换）→
 *   解码器重建。低延迟无 B 帧假设由 PC 编码侧保证。
 *
 * 线程铁律：通道线程体外层兜底 catch（后台线程异常=杀进程）。
 */
class DisplayActivity : AppCompatActivity() {

    companion object {
        private const val TAG = "DisplayActivity"
        /** 会话结束回调（用户返回键/finish 时触发；service 用它把 screenExtendOn 归位并上报 state）。 */
        @Volatile var onClosed: (() -> Unit)? = null
        @Volatile private var instance: DisplayActivity? = null

        /** 副屏会话是否存活（startScreen 延迟验证用：ColorOS 会静默拦截后台拉起而不抛异常）。 */
        val isShowing: Boolean get() = instance != null

        /** screen.stop 路径：关闭存活中的副屏（无实例则空操作）。 */
        fun finishIfShowing() {
            instance?.finish()
        }

        @Volatile private var sessionSeq = 0L

        /** 使当前副屏会话失效（stopScreen/服务销毁调用）：既有实例的 onDestroy 不再
         *  清理接线、不再回发 onClosed——快速 stop→start 的窗口期旧实例不得拆新会话的台。 */
        fun invalidateSession() { sessionSeq++ }
    }

    private lateinit var surfaceView: SurfaceView
    private var loadingView: android.view.View? = null
    private val firstFrameShown = java.util.concurrent.atomic.AtomicBoolean(false)
    private var displayChannel: DisplayChannel? = null
    private var mySession = 0L   // 本实例所属副屏会话代（onCreate 捕获，onDestroy 与 sessionSeq 对账）
    @Volatile private var surface: Surface? = null

    // 解码器状态（全部访问都在通道线程的 onAccessUnit @Synchronized 内；releaseDecoder 同锁）
    private var codec: MediaCodec? = null
    private var csdS: ByteArray? = null
    private var csdP: ByteArray? = null
    private var sawKey = false
    private var zeroSizeConfigSkips = 0

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        instance = this
        mySession = sessionSeq
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        surfaceView = SurfaceView(this)
        // 加载占位层——隧道/出流建立前显示"等待 PC 画面…"，首帧渲染后隐藏
        val loading = android.widget.LinearLayout(this).apply {
            orientation = android.widget.LinearLayout.VERTICAL
            gravity = android.view.Gravity.CENTER
            setBackgroundColor(0xFF17181C.toInt())
            addView(android.widget.ProgressBar(this@DisplayActivity).apply {
                isIndeterminate = true
            })
            addView(android.widget.TextView(this@DisplayActivity).apply {
                text = getString(R.string.display_waiting)
                textSize = 14f
                setTextColor(0xFF8A8F99.toInt())
                gravity = android.view.Gravity.CENTER
                setPadding(0, 24, 0, 0)
            })
        }
        val root = android.widget.FrameLayout(this)
        root.addView(surfaceView)
        root.addView(loading, android.widget.FrameLayout.LayoutParams(
            android.view.ViewGroup.LayoutParams.MATCH_PARENT,
            android.view.ViewGroup.LayoutParams.MATCH_PARENT))
        loadingView = loading
        setContentView(root)
        applyImmersive()
        // 旋转重建（无 configChanges，整销整建）后 ColorOS 过渡动画会短暂重现状态栏，
        // insets hide 与窗口重排竞态时可能丢失=状态栏留在画面上。延迟补一次兜底。
        window.decorView.postDelayed({ if (!isFinishing && !isDestroyed) applyImmersive() }, 400)

        surfaceView.holder.addCallback(object : SurfaceHolder.Callback {
            override fun surfaceCreated(holder: SurfaceHolder) {
                surface = holder.surface
            }
            override fun surfaceChanged(holder: SurfaceHolder, format: Int, width: Int, height: Int) {}
            override fun surfaceDestroyed(holder: SurfaceHolder) {
                surface = null
                releaseDecoder()
            }
        })

        startChannel()
    }

    /** 副屏沉浸全屏——隐藏状态栏/导航栏，下滑临时呼出。 */
    private fun applyImmersive() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
            window.attributes = window.attributes.apply {
                layoutInDisplayCutoutMode =
                    android.view.WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
            }
        }
        androidx.core.view.WindowCompat.setDecorFitsSystemWindows(window, false)
        val controller = androidx.core.view.WindowCompat.getInsetsController(window, window.decorView)
        controller.systemBarsBehavior =
            androidx.core.view.WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
        controller.hide(androidx.core.view.WindowInsetsCompat.Type.systemBars())
    }

    override fun onResume() {
        super.onResume()
        applyImmersive()   // 旋转重建/焦点竞态后补隐（onCreate 里的 hide 可能被过渡动画顶掉）
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) applyImmersive()   // 对话框/手势后重新隐藏
    }

    /** 返回键：切回软件主页（副屏常由后台拉起，返回栈里未必有主页面）。 */
    @Deprecated("Deprecated in Java")
    override fun onBackPressed() {
        startActivity(android.content.Intent(this, MainActivity::class.java)
            .addFlags(android.content.Intent.FLAG_ACTIVITY_NEW_TASK))
        finish()
    }

    private fun startChannel() {
        if (displayChannel != null) return
        // 上报本机屏幕物理分辨率（横向归一），PC 对齐 VDD 桌面分辨率
        val dm = resources.displayMetrics
        val sw = maxOf(dm.widthPixels, dm.heightPixels).coerceAtMost(2560)
        val sh = minOf(dm.widthPixels, dm.heightPixels).coerceAtMost(1600)
        val channel = DisplayChannel(
            onAccessUnit = { data, isKey, ptsUs -> onAccessUnit(data, isKey, ptsUs) },
            onLog = { msg -> android.util.Log.i(TAG, "Display: $msg") },
            screenReport = "${sw}x${sh}",
            onConnectionChanged = { connected ->
                // 仅在真实断连（拓扑切换/USB 断开/PC 重启）时重新显示"等待画面"，
                // PC 静止屏按设计跳过推帧时连接仍存活，绝不闪烁遮罩。
                if (!connected) {
                    firstFrameShown.set(false)
                    if (!isFinishing && !isDestroyed) {
                        runOnUiThread { loadingView?.visibility = android.view.View.VISIBLE }
                    }
                }
            }
        )
        displayChannel = channel
        channel.start()
    }

    private fun stopChannel() {
        // 先停通道再释放解码器：反序时 stop 期间在途的关键帧会在 release 之后重建 codec（泄漏）
        displayChannel?.stop()
        releaseDecoder()
        displayChannel = null
    }

    // ---------------- 解码（通道线程同步调用；SPS/PPS 代际变化重建） ----------------

    @Synchronized
    private fun onAccessUnit(data: ByteArray, isKey: Boolean, ptsUs: Long) {
        val surface = surface ?: return   // 无 Surface 不解码（省电）
        // 关键帧提取/校验 SPS/PPS；代际变化或首次 → 配置解码器
        if (isKey) {
            val spsPps = extractSpsPps(data)
            if (spsPps != null) {
                val (sps, pps) = spsPps
                val genChanged = csdS != null && !(csdS.contentEquals(sps) && csdP.contentEquals(pps))
                if (codec == null || genChanged) {
                    try {
                        configureDecoder(surface, sps, pps)
                        sawKey = false
                    } catch (e: Exception) {
                        // 配置失败不杀会话：归零重试（下一关键帧再来）
                        codec = null
                        csdS = null; csdP = null
                        if (e !is IllegalStateException || e.message != "no stream size yet") {
                            android.util.Log.w(TAG, "decoder configure failed: ${e.message}")
                        }
                        return
                    }
                }
            }
        }
        val c = codec ?: return
        if (!sawKey) {
            if (!isKey) return   // 等首个关键帧
            sawKey = true
        }
        try {
            val idx = c.dequeueInputBuffer(10_000)
            if (idx >= 0) {
                val bb = c.getInputBuffer(idx)
                if (bb != null) {
                    if (data.size > bb.capacity()) {
                        // 截断送解码=花屏且掩盖错误：整帧丢弃并复位关键帧门，等下一关键帧
                        // 重新同步。已 dequeue 的输入缓冲必须 flush 归还（不 flush=泄漏一枚，
                        // 反复触发后 dequeueInputBuffer 恒 -1 永久哑火）
                        android.util.Log.w(TAG, "AU ${data.size}B > codec input ${bb.capacity()}B — dropped, flushed")
                        sawKey = false
                        try { c.flush() } catch (_: Exception) {}
                        return
                    }
                    bb.clear()
                    bb.put(data, 0, data.size)
                    c.queueInputBuffer(idx, 0, data.size, ptsUs, 0)
                }
            }
            while (true) {
                val info = MediaCodec.BufferInfo()
                val out = c.dequeueOutputBuffer(info, 0)
                when {
                    out >= 0 -> {
                        c.releaseOutputBuffer(out, true)   // true=渲染到 Surface
                        // 首帧（含断连重连后的首帧）渲染即收起加载占位层
                        if (firstFrameShown.compareAndSet(false, true)) {
                            runOnUiThread { loadingView?.visibility = android.view.View.GONE }
                        }
                    }
                    out == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED -> {}
                    else -> break
                }
            }
        } catch (e: MediaCodec.CodecException) {
            // 运行期解码器死亡/错误态：不重建则永久黑屏（坏实例逐 AU 失败）——
            // 释放后下一关键帧走重建路径
            android.util.Log.w(TAG, "codec exception, rebuilding: ${e.message}")
            releaseDecoder()
        } catch (e: Exception) {
            android.util.Log.w(TAG, "decode: ${e.message}")
        }
    }

    private fun configureDecoder(surface: Surface, sps: ByteArray, pps: ByteArray) {
        try { codec?.stop() } catch (_: Exception) {}
        try { codec?.release() } catch (_: Exception) {}
        codec = null
        // ColorOS 的 c2 解码器拒绝 0×0+csd 配置（IAE null 杀会话）：优先用 PC 握手补发的真实宽高；
        // 仍拿不到则跳过本次配置（每关键帧一次重试的无限异常循环只会刷日志+黑屏，记一次计数日志）
        val w = displayChannel?.streamWidth ?: 0
        val h = displayChannel?.streamHeight ?: 0
        if (w <= 0 || h <= 0) {
            zeroSizeConfigSkips++
            if (zeroSizeConfigSkips == 1 || zeroSizeConfigSkips % 20 == 0) {
                android.util.Log.w(TAG, "decoder config skipped: no WxH line from PC (skips=$zeroSizeConfigSkips)")
            }
            throw IllegalStateException("no stream size yet")
        }
        val fmt = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, w, h).apply {
            setByteBuffer("csd-0", ByteBuffer.wrap(sps))
            setByteBuffer("csd-1", ByteBuffer.wrap(pps))
        }
        // configure/start 抛出时半成品实例必须就地释放（apply 中途抛=实例失联泄漏）
        val c = MediaCodec.createDecoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
        try {
            c.configure(fmt, surface, null, 0)
            c.start()
        } catch (e: Exception) {
            try { c.release() } catch (_: Exception) {}
            throw e
        }
        codec = c
        csdS = sps
        csdP = pps
        android.util.Log.i(TAG, "decoder configured ${w}x${h}")
    }

    /** 释放解码器。@Synchronized 与 onAccessUnit 同一监视器：主线程 surfaceDestroyed/
     *  onDestroy 调用与通道线程的 configure/queue 交错时，否则可泄漏一个绑定已销毁
     *  Surface 的活 MediaCodec（codec=null 读取与新建之间的窗口）。 */
    @Synchronized
    private fun releaseDecoder() {
        val c = codec
        codec = null
        try { c?.stop() } catch (_: Exception) {}
        try { c?.release() } catch (_: Exception) {}
        csdS = null; csdP = null; sawKey = false
    }

    private fun extractSpsPps(au: ByteArray): Pair<ByteArray, ByteArray>? {
        val ranges = H264Bitstream.nalRanges(au)
        var sps: ByteArray? = null
        var pps: ByteArray? = null
        for (r in ranges) {
            if (r.type == 7 && sps == null) sps = au.copyOfRange(r.startCodeStart, r.end)
            if (r.type == 8 && pps == null) pps = au.copyOfRange(r.startCodeStart, r.end)
        }
        return if (sps != null && pps != null) sps to pps else null
    }

    override fun onDestroy() {
        stopChannel()
        val changing = isChangingConfigurations
        if (!changing) {
            // 仅真实关闭才清静态接线与触发 onClosed：
            // ① 旋转/配置变化重建时不清（新实例直接复用静态接线）；
            // ② 快速 stop→start 时旧实例的迟到 onDestroy 不得清掉新会话的 onClosed
            //    （身份守卫，与 instance 同款）。
            if (instance === this) {
                val mine = mySession == sessionSeq   // 会话已被 stopScreen 失效：接线归新会话/调用方管，不拆不回发
                instance = null
                if (mine) {
                    val cb = onClosed
                    onClosed = null
                    cb?.invoke()
                }
            }
        }
        super.onDestroy()
    }
}
