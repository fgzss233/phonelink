package com.github.digitallyrefined.androidipcamera.helpers

import android.content.Context
import android.media.AudioDeviceInfo
import android.media.AudioManager
import android.os.Build
import android.os.SystemClock
import android.util.Log
import kotlin.math.log10
import kotlin.math.max
import kotlin.math.sqrt

/**
 * 回声治理三件套（算法参考 Owlmic Echo.kt）：
 * 麦克风与喇叭共存时，"手机外放的声音被自己麦克风拾回 → 微信对方听到自己"
 * 的声学回环按三层纵深治理：
 *
 * ①系统 AEC（MergedStreamSender.applyEchoCancel 三件套：VOICE_COMMUNICATION 源
 *   +AcousticEchoCanceler 挂载+AGC 强关）——但喇叭恒走 MEDIA usage（避开通话音量流），
 *   部分机型 AEC 参考信号不覆盖 MEDIA 输出 → AEC 单独不可靠；
 * ②[CallMode]：麦克风回声消除∧喇叭同开且外放出手机自身扬声器（无耳机）时进入
 *   MODE_IN_COMMUNICATION 并把通信路由显式钉在内置扬声器（该模式默认送听筒）——
 *   给系统 AEC 最佳工作条件；插拔耳机即时重估，不重启任何流；
 * ③[EchoSuppressor]：残留回声安全网——学习"外放回来多少进麦克风"（3s 耦合度），
 *   纯回声段压 24dB，人声高出回声 6dB 放行（双工可同时说话）。不依赖任何厂商支持。
 *
 * 数据流：SpeakerPlayer 播线程每写一块 → [EchoLink.farEnd] 记外放电平；MergedStreamSender
 * 采集线程每 5ms 块 → farEnd.loudest() 取 300ms 窗内外放峰值 → [EchoSuppressor] 处理后
 * 再发送。FarEnd 写读跨线程，synchronized 兜底（写 200 次/秒、读 200 次/秒，开销可忽略）。
 */

/** 一段 16-bit LE PCM 的电平（dBFS，满幅 32768 为 0dB；静音地板 -100）。单/双声道通用（全样本 RMS）。 */
internal fun levelDbLe(buf: ByteArray, byteLen: Int): Float {
    val n = byteLen / 2
    if (n <= 0) return SILENT_DB
    var sum = 0.0
    for (i in 0 until n) {
        val o = i * 2
        val s = ((buf[o + 1].toInt() shl 8) or (buf[o].toInt() and 0xFF)).toShort().toFloat()
        sum += s.toDouble() * s.toDouble()
    }
    val rms = sqrt(sum / n)
    return if (rms <= 0.0) SILENT_DB else max(SILENT_DB, (20 * log10(rms / 32768)).toFloat())
}

private const val SILENT_DB = -100f

/** 喇叭→麦克风的外放电平参考总线（SpeakerPlayer 写、MergedStreamSender 读的跨组件单例）。 */
object EchoLink {
    val farEnd = FarEnd()
}

/**
 * 最近外放过什么（Owlmic Echo.kt FarEnd 同构）：每块电平+时间戳的环形记录，由喇叭播线程写。
 * [loudest] 返回窗内外放峰值——回声衰减不过数百毫秒，窗内任何响度都可能此刻正抵达麦克风。
 */
class FarEnd(private val now: () -> Long = { SystemClock.elapsedRealtime() }) {
    private val levels = FloatArray(SLOTS) { SILENT_DB }
    private val times = LongArray(SLOTS) { Long.MIN_VALUE / 2 }
    private var at = 0

    @Synchronized
    fun played(levelDb: Float) {
        levels[at] = levelDb
        times[at] = now()
        at = (at + 1) % SLOTS
    }

    /** 最近 [windowMs] 的外放峰值：输出缓冲+空气+输入缓冲的往返上限取 300ms（Owlmic 同值）。 */
    @Synchronized
    fun loudest(windowMs: Long = WINDOW_MS): Float {
        val t = now()
        var max = SILENT_DB
        for (i in 0 until SLOTS) if (t - times[i] <= windowMs && levels[i] > max) max = levels[i]
        return max
    }

    private companion object {
        /** 64 槽 ×5ms = 320ms，覆盖 300ms 窗。 */
        const val SLOTS = 64
        const val WINDOW_MS = 300L
    }
}

/**
 * 残留回声抑制器（Owlmic Echo.kt EchoSuppressor 适配 ByteArray/LE）：系统 AEC 压不掉的
 * 回声在此兜底。原理：外放暂停的间隙麦克风听到的就是纯回声——每 [BLOCK_MS] 毫秒取一次
 * "麦克风电平 − 外放电平"的最小值（=耦合度：外放回来多少），3 秒滑窗取最弱耦合为当前估计；
 * 麦克风电平不超过估计回声时压 24dB，高出 6dB 判为近端人声放行（双工）。系统 AEC 工作正常
 * 时学到的耦合很弱，压制动不触发。
 *
 * 按块参数化（PhoneLink 采集块 5ms mono 44.1k / Owlmic 10ms 48k）：块数固定 15×200ms=3s。
 */
class EchoSuppressor(
    frameMs: Int,
    private val sampleRate: Int,
    private val onLog: ((String) -> Unit)? = null,
) {
    /** 每块帧数：200ms / 采集块时长（5ms 块=40 帧）。 */
    private val blockFrames = (BLOCK_MS / frameMs).coerceAtLeast(1)

    /** 每个 200ms 块的最小耦合观测，旧→新排列。 */
    private val blocks = arrayOfNulls<Float>(BLOCKS)
    private var at = 0
    private var current: Float? = null
    private var inBlock = 0
    private var gain = 1f
    private var couplingLogged = false

    /** 当前耦合度估计（dB，越负漏得越少）；未学满 3s 时含进行中的块。 */
    val couplingDb: Float?
        get() = (blocks.filterNotNull() + listOfNotNull(current)).minOrNull()

    /** 就地缩放 [buf] 前 [byteLen] 字节：仅回声段压下，近端人声放行。[farDb] 为 300ms 窗内外放峰值。 */
    fun process(buf: ByteArray, byteLen: Int, farDb: Float) {
        val micDb = levelDbLe(buf, byteLen)
        val target = target(micDb, farDb)
        val start = gain
        val n = byteLen / 2
        if (n <= 0) return
        if (target == 1f && start == 1f) return   // 全通快速路径：外放静默/近端人声，逐样本缩放可省
        // 压下限 2.5ms 内完成（回声起音也一起压掉）；回升横跨整块（人声进入平滑无台阶）
        val ramp = max(1, sampleRate / 400)   // 2.5ms 的样本数
        for (i in 0 until n) {
            val g = if (target < start) target + (start - target) * max(0f, 1f - i / ramp.toFloat())
            else start + (target - start) * (i + 1) / n
            val o = i * 2
            val s = ((buf[o + 1].toInt() shl 8) or (buf[o].toInt() and 0xFF)).toShort().toInt()
            val v = (s * g).toInt().coerceIn(-32768, 32767)
            buf[o] = (v and 0xFF).toByte()
            buf[o + 1] = ((v shr 8) and 0xFF).toByte()
        }
        gain = target
    }

    /** 本块的目标增益（Owlmic Echo.kt target 同式）。 */
    fun target(micDb: Float, farDb: Float): Float {
        if (farDb < FAR_ACTIVE_DB) return 1f
        learn(micDb - farDb)
        // 未学满 3s 前保守假定外放原样回来（耦合 0dB）
        val echoDb = farDb + (couplingDb ?: 0f)
        if (!couplingLogged && blocks.all { it != null }) {
            couplingLogged = true
            onLog?.invoke("echo coupling learned: ${"%.1f".format(couplingDb ?: 0f)}dB")
        }
        return if (micDb > echoDb + DOUBLE_TALK_DB) 1f else SUPPRESSED
    }

    /** 回声消除关闭（或外放停了）时清空学习态：下次同开重新学。 */
    fun reset() {
        blocks.fill(null)
        current = null
        inBlock = 0
        at = 0
        gain = 1f
        couplingLogged = false
    }

    private fun learn(observed: Float) {
        val o = observed.coerceIn(MIN_COUPLING_DB, MAX_COUPLING_DB)
        current = current?.let { minOf(it, o) } ?: o
        if (++inBlock == blockFrames) {
            blocks[at] = current
            at = (at + 1) % BLOCKS
            current = null
            inBlock = 0
        }
    }

    private companion object {
        /** 外放低于此电平（dBFS）不留值得压的回声。 */
        const val FAR_ACTIVE_DB = -55f

        /** 人声高出估计回声此分贝判为近端说话（双工门限）。 */
        const val DOUBLE_TALK_DB = 6f

        /** -24dB：把回声压到房间本底之下。 */
        const val SUPPRESSED = 0.063f

        const val MIN_COUPLING_DB = -60f
        const val MAX_COUPLING_DB = 10f

        /** 3s 学习窗 = 15 块 × 200ms；块内逐块取最小（语音总有停顿，停顿处测到纯回声）。 */
        const val BLOCK_MS = 200
        const val BLOCKS = 15
    }
}

/**
 * Android 通信模式（Owlmic Echo.kt CallMode 适配）：多数机型系统 AEC 需要它才"听得见"
 * 外放。麦克风回声消除∧喇叭同开且声音出手机自身扬声器（耳机无声学回环，不需要）时进入
 * MODE_IN_COMMUNICATION 并显式把通信路由钉在内置扬声器——该模式默认把声音送听筒。
 * 任一侧停止（或插上耳机）即恢复手机原 mode；插拔耳机即时切换不重启任何流。
 */
class CallMode(private val context: Context) {
    private val audio = context.getSystemService(Context.AUDIO_SERVICE) as AudioManager
    private var previous: Int? = null

    fun update(micIsolated: Boolean, speakerActive: Boolean) = set(wanted(micIsolated, speakerActive, headset()))

    fun release() = set(false)

    private fun set(on: Boolean) {
        if (on == (previous != null)) return
        if (on) {
            previous = audio.mode
            runCatching { audio.mode = AudioManager.MODE_IN_COMMUNICATION }
            route(toSpeaker = true)
            Log.i(TAG, "call mode ON: MODE_IN_COMMUNICATION + builtin speaker (AEC reference path)")
        } else {
            route(toSpeaker = false)
            runCatching { audio.mode = previous ?: AudioManager.MODE_NORMAL }
            previous = null
            Log.i(TAG, "call mode OFF: restored normal mode")
        }
    }

    private fun route(toSpeaker: Boolean) {
        runCatching {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                val speaker = audio.availableCommunicationDevices.firstOrNull {
                    it.type == AudioDeviceInfo.TYPE_BUILTIN_SPEAKER
                }
                if (toSpeaker && speaker != null) audio.setCommunicationDevice(speaker) else audio.clearCommunicationDevice()
            } else {
                @Suppress("DEPRECATION")
                audio.isSpeakerphoneOn = toSpeaker
            }
        }
    }

    private fun headset(): Boolean =
        audio.getDevices(AudioManager.GET_DEVICES_OUTPUTS).any { it.type in HEADSETS }

    companion object {
        private const val TAG = "EchoSupport"

        /** 只在有意义时进入：双向都开且回声消除生效、外放出手机自身扬声器。 */
        fun wanted(micIsolated: Boolean, speakerActive: Boolean, headset: Boolean) =
            micIsolated && speakerActive && !headset

        /** AudioDeviceInfo.TYPE_HEARING_AID (API 28) 与 TYPE_BLE_HEADSET (API 31) 按值引用兼容低版本。 */
        private const val TYPE_HEARING_AID = 23
        private const val TYPE_BLE_HEADSET = 26

        private val HEADSETS = setOf(
            AudioDeviceInfo.TYPE_WIRED_HEADPHONES,
            AudioDeviceInfo.TYPE_WIRED_HEADSET,
            AudioDeviceInfo.TYPE_USB_HEADSET,
            AudioDeviceInfo.TYPE_BLUETOOTH_A2DP,
            AudioDeviceInfo.TYPE_BLUETOOTH_SCO,
            TYPE_HEARING_AID,
            TYPE_BLE_HEADSET,
        )
    }
}
